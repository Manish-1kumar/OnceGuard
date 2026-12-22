using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Leonix.OnceGuard.PostgreSql;
using Leonix.OnceGuard.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Leonix.OnceGuard.Benchmarks;

/// <summary>
/// Throughput harness for the scenarios that BenchmarkDotNet does not fit well:
///   b3 &lt;distinct|hot&gt; &lt;seconds&gt;        contention: throughput with many workers on distinct or hot keys
///   b4 &lt;rows&gt; &lt;seconds&gt;                 purge throughput while claims run
///   b6 &lt;rows&gt; &lt;samples&gt;                 claim latency against a growing table
/// Uses ONCEGUARD_BENCH_POSTGRES when set, otherwise ONCEGUARD_BENCH_SQLSERVER.
/// </summary>
internal static class ThroughputHarness
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: --throughput <b3|b4|b6> ...");
            return 2;
        }

        var usePostgres = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ONCEGUARD_BENCH_POSTGRES"));
        var connectionString = Environment.GetEnvironmentVariable(
            usePostgres ? "ONCEGUARD_BENCH_POSTGRES" : "ONCEGUARD_BENCH_SQLSERVER");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Console.Error.WriteLine("Set ONCEGUARD_BENCH_POSTGRES or ONCEGUARD_BENCH_SQLSERVER.");
            return 2;
        }

        var schema = "og_bench_" + Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddLogging();
        if (usePostgres)
        {
            services.AddOnceGuard(guard => guard.UsePostgreSql(NpgsqlDataSource.Create(connectionString), pg => pg.Schema = schema));
            services.AddSingleton(new ConnectionInfo(true, connectionString, schema));
        }
        else
        {
            services.AddOnceGuard(guard => guard.UseSqlServer(connectionString, sql => sql.Schema = schema));
            services.AddSingleton(new ConnectionInfo(false, connectionString, schema));
        }

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IOnceGuardSchemaManager>().EnsureCreatedAsync();

        try
        {
            return args[0] switch
            {
                "b3" => await ContentionAsync(provider, args[1..]),
                "b4" => await PurgeAsync(provider, args[1..]),
                "b6" => await TableSizeAsync(provider, args[1..]),
                _ => throw new ArgumentException($"Unknown scenario '{args[0]}'."),
            };
        }
        finally
        {
            await using var connection = await OpenAsync(connectionString, usePostgres);
            await using var command = connection.CreateCommand();
            command.CommandText = usePostgres
                ? $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;"
                : $"""
                   DROP TABLE IF EXISTS [{schema}].[processed_keys_leases];
                   DROP TABLE IF EXISTS [{schema}].[processed_keys];
                   DROP SCHEMA IF EXISTS [{schema}];
                   """;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<int> ContentionAsync(IServiceProvider provider, string[] args)
    {
        var hot = args.Length > 0 && args[0] == "hot";
        var seconds = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 30;
        const int workers = 16;

        var guard = provider.GetRequiredService<IOnceGuard>();
        var info = provider.GetRequiredService<ConnectionInfo>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        long claimed = 0;
        long duplicates = 0;
        var stopwatch = Stopwatch.StartNew();

        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
        {
            var index = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    var keyValue = hot ? "hot-key" : $"key-{worker}-{index++}";
                    await using var connection = await OpenAsync(info.ConnectionString, info.IsPostgres);
                    await using var transaction = await connection.BeginTransactionAsync(cts.Token);
                    var result = await guard.TryClaimAsync(transaction, new IdempotencyKey("b3", keyValue), cts.Token);
                    if (result.Status == ClaimStatus.Claimed)
                    {
                        Interlocked.Increment(ref claimed);
                    }
                    else
                    {
                        Interlocked.Increment(ref duplicates);
                    }

                    await transaction.CommitAsync(cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    break;
                }
                catch (DbException) when (cts.IsCancellationRequested)
                {
                    // The driver reports a cancelled command as a database error. The time box ended.
                    break;
                }
            }
        })).ToArray();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // The time box ended.
        }

        stopwatch.Stop();
        var total = claimed + duplicates;
        Console.WriteLine($"B3 contention ({(hot ? "hot" : "distinct")}) on {info.Engine}: {workers} workers, {stopwatch.Elapsed.TotalSeconds:F1} s");
        Console.WriteLine($"  claims/s: {total / stopwatch.Elapsed.TotalSeconds:F0}, claimed: {claimed}, duplicate: {duplicates}");
        return 0;
    }

    private static async Task<int> PurgeAsync(IServiceProvider provider, string[] args)
    {
        var rows = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 1_000_000;
        var seconds = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 60;
        var guard = provider.GetRequiredService<IOnceGuard>();
        var maintenance = provider.GetRequiredService<IOnceGuardMaintenance>();
        var info = provider.GetRequiredService<ConnectionInfo>();

        Console.WriteLine($"B4 seeding {rows} expired keys...");
        await SeedExpiredKeysAsync(info, rows);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        var claimTask = Task.Run(async () =>
        {
            var counter = 0;
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await using var connection = await OpenAsync(info.ConnectionString, info.IsPostgres);
                    await using var transaction = await connection.BeginTransactionAsync(cts.Token);
                    await guard.TryClaimAsync(
                        transaction,
                        new IdempotencyKey("b4-claims", $"key-{Interlocked.Increment(ref counter)}"),
                        cts.Token);
                    await transaction.CommitAsync(cts.Token);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    break;
                }
                catch (DbException) when (cts.IsCancellationRequested)
                {
                    // The driver reports a cancelled command as a database error. The time box ended.
                    break;
                }
            }
        });

        long purged = 0;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (!cts.IsCancellationRequested)
            {
                purged += await maintenance.PurgeExpiredAsync(1000, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // The time box ended.
        }
        catch (DbException) when (cts.IsCancellationRequested)
        {
            // The driver reports a cancelled command as a database error. The time box ended.
        }
        finally
        {
            await claimTask.ContinueWith(static _ => { }, TaskScheduler.Default);
        }

        stopwatch.Stop();
        Console.WriteLine($"B4 purge on {info.Engine}: purged {purged} rows in {stopwatch.Elapsed.TotalSeconds:F1} s ({purged / stopwatch.Elapsed.TotalSeconds:F0} rows/s) while claims ran");
        return 0;
    }

    private static async Task<int> TableSizeAsync(IServiceProvider provider, string[] args)
    {
        var rows = args.Length > 0 ? int.Parse(args[0], CultureInfo.InvariantCulture) : 10_000;
        var samples = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 1000;
        var guard = provider.GetRequiredService<IOnceGuard>();
        var info = provider.GetRequiredService<ConnectionInfo>();

        Console.WriteLine($"B6 seeding {rows} live keys...");
        await SeedLiveKeysAsync(info, rows);

        var stopwatch = new Stopwatch();
        for (var i = 0; i < samples; i++)
        {
            await using var connection = await OpenAsync(info.ConnectionString, info.IsPostgres);
            await using var transaction = await connection.BeginTransactionAsync();
            stopwatch.Start();
            await guard.TryClaimAsync(transaction, new IdempotencyKey("b6", $"dup-{i}"));
            stopwatch.Stop();
            await transaction.RollbackAsync();
        }

        Console.WriteLine($"B6 per-key size in a table of {rows} rows on {info.Engine}: {stopwatch.Elapsed.TotalMilliseconds / samples:F3} ms/claim (duplicate path)");
        return 0;
    }

    private static Task SeedExpiredKeysAsync(ConnectionInfo info, int rows) =>
        SeedKeysAsync(info, rows, "b4", "expired-", "DATEADD(DAY, -2, SYSDATETIMEOFFSET())", "DATEADD(DAY, -1, SYSDATETIMEOFFSET())", "now() - interval '2 days'", "now() - interval '1 day'");

    private static Task SeedLiveKeysAsync(ConnectionInfo info, int rows) =>
        SeedKeysAsync(info, rows, "b6", "dup-", "SYSDATETIMEOFFSET()", "DATEADD(DAY, 7, SYSDATETIMEOFFSET())", "now()", "now() + interval '7 days'");

    private static async Task SeedKeysAsync(
        ConnectionInfo info,
        int rows,
        string scope,
        string prefix,
        string sqlServerClaimedAt,
        string sqlServerExpiresAt,
        string postgresClaimedAt,
        string postgresExpiresAt)
    {
        await using var connection = await OpenAsync(info.ConnectionString, info.IsPostgres);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 0;
        var firstIndex = scope == "b4" ? 1 : 0;
        command.CommandText = info.IsPostgres
            ? $"""
               INSERT INTO "{info.Schema}"."processed_keys" (scope, key, claim_token, fingerprint, claimed_at, expires_at)
               SELECT '{scope}', '{prefix}' || g, gen_random_uuid(), NULL, {postgresClaimedAt}, {postgresExpiresAt}
               FROM generate_series({firstIndex}, {rows - 1 + firstIndex}) AS g;
               """
            : $"""
               DECLARE @done bigint = 0;
               WHILE @done < {rows}
               BEGIN
                   DECLARE @batch int = CASE WHEN {rows} - @done > 1000000 THEN 1000000 ELSE {rows} - @done END;
                   ;WITH numbers AS (
                       SELECT TOP (@batch) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
                       FROM sys.all_objects a CROSS JOIN sys.all_objects b
                   )
                   INSERT INTO [{info.Schema}].[processed_keys] ([scope], [key], claim_token, fingerprint, claimed_at, expires_at)
                   SELECT '{scope}', '{prefix}' + CAST({firstIndex} + @done + n AS nvarchar(20)), NEWID(), NULL,
                          {sqlServerClaimedAt}, {sqlServerExpiresAt}
                   FROM numbers;
                   SET @done += @@ROWCOUNT;
               END;
               """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<DbConnection> OpenAsync(string connectionString, bool isPostgres)
    {
        DbConnection connection = isPostgres
            ? new NpgsqlConnection(connectionString)
            : new SqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private sealed record ConnectionInfo(bool IsPostgres, string ConnectionString, string Schema)
    {
        public string Engine => IsPostgres ? "PostgreSQL" : "SQL Server";
    }
}
