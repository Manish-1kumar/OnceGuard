using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using DbRelay;
using DbRelay.Configuration;
using DbRelay.PostgreSql;
using DbRelay.SqlServer;
using Leonix.OnceGuard.PostgreSql;
using Leonix.OnceGuard.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Leonix.OnceGuard.Soak;

/// <summary>Message written to the DbRelay outbox by the producer.</summary>
public sealed record SinkMessage(Guid Id);

internal static class SoakRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: <run|produce|consume|verify> <postgres|sqlserver> ...");
            return 2;
        }

        var settings = SoakSettings.FromEngine(args[1]);
        return args[0] switch
        {
            "run" => await RunFullSoakAsync(settings, ParseInt(args, 2, 1000), ParseInt(args, 3, 60)),
            "produce" => await ProduceModeAsync(settings, ParseInt(args, 2, 1000)),
            "consume" => await ConsumeModeAsync(settings, ParseInt(args, 2, 60)),
            "verify" => await VerifyModeAsync(settings, ParseInt(args, 2, 0)),
            _ => throw new ArgumentException($"Unknown mode '{args[0]}'."),
        };
    }

    private static async Task<int> RunFullSoakAsync(SoakSettings settings, int count, int chaosSeconds)
    {
        await ResetAndCreateAsync(settings);
        await ProduceAsync(settings, count);

        if (chaosSeconds > 0)
        {
            await ChaosAsync(settings, chaosSeconds);
        }

        await DrainAsync(settings, count, TimeSpan.FromSeconds(180));
        return await VerifyAsync(settings, count);
    }

    private static async Task<int> ProduceModeAsync(SoakSettings settings, int count)
    {
        await ResetAndCreateAsync(settings);
        await ProduceAsync(settings, count);
        return 0;
    }

    private static async Task<int> ConsumeModeAsync(SoakSettings settings, int seconds)
    {
        await using var provider = BuildConsumerProvider(settings);
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var hosted in hostedServices)
        {
            await hosted.StartAsync(CancellationToken.None);
        }

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds));
        }
        finally
        {
            foreach (var hosted in Enumerable.Reverse(hostedServices))
            {
                await hosted.StopAsync(CancellationToken.None);
            }
        }

        return 0;
    }

    private static async Task<int> VerifyModeAsync(SoakSettings settings, int expected)
    {
        return await VerifyAsync(settings, expected);
    }

    private static async Task ResetAndCreateAsync(SoakSettings settings)
    {
        await using (var connection = await OpenAsync(settings))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = settings.IsPostgres
                ? $"""DROP SCHEMA IF EXISTS "{settings.Schema}" CASCADE;"""
                : $"""
                   DROP TABLE IF EXISTS [{settings.Schema}].[sink_rows];
                   DROP TABLE IF EXISTS [{settings.Schema}].[outbox];
                   DROP TABLE IF EXISTS [{settings.Schema}].[processed_keys];
                   DROP SCHEMA IF EXISTS [{settings.Schema}];
                   """;
            await command.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(settings);
        ConfigureOnceGuard(services, settings);
        services.AddDbRelay(relay =>
        {
            ConfigureOutbox(relay, settings);
            relay.DisableDispatcher();
            relay.ConfigureMaintenance(m => m.CleanupEnabled = false);
        });
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<IOnceGuardSchemaManager>().EnsureCreatedAsync();
        await provider.GetRequiredService<IOutboxSchemaManager>().EnsureCreatedAsync();

        await using (var connection = await OpenAsync(settings))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = settings.IsPostgres
                ? $"""CREATE TABLE IF NOT EXISTS "{settings.Schema}"."sink_rows" (message_id uuid NOT NULL);"""
                : $"""
                   IF OBJECT_ID(N'[{settings.Schema}].[sink_rows]', N'U') IS NULL
                   CREATE TABLE [{settings.Schema}].[sink_rows] (message_id uniqueidentifier NOT NULL);
                   """;
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task ProduceAsync(SoakSettings settings, int count)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(settings);
        ConfigureOnceGuard(services, settings);
        services.AddDbRelay(relay =>
        {
            ConfigureOutbox(relay, settings);
            relay.DisableDispatcher();
            relay.ConfigureMaintenance(m => m.CleanupEnabled = false);
        });
        await using var provider = services.BuildServiceProvider();
        var outbox = provider.GetRequiredService<IOutbox>();

        for (var i = 0; i < count; i++)
        {
            await outbox.EnqueueStandaloneAsync(new SinkMessage(Guid.NewGuid()));
            if ((i + 1) % 500 == 0)
            {
                Console.WriteLine($"Produced {i + 1}/{count} messages");
            }
        }
    }

    private static async Task ChaosAsync(SoakSettings settings, int seconds)
    {
        var random = new Random(20261221);
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var kills = 0;
        while (DateTime.UtcNow < deadline)
        {
            using var child = StartConsumerChild(settings, childSeconds: 300);
            var lifetime = random.Next(300, 1500);
            await Task.Delay(Math.Min(lifetime, Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds)));

            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
                kills++;
            }
        }

        Console.WriteLine($"Chaos finished: killed the consumer {kills} times");
    }

    private static async Task DrainAsync(SoakSettings settings, int expected, TimeSpan timeout)
    {
        using var child = StartConsumerChild(settings, childSeconds: (int)timeout.TotalSeconds + 10);
        var deadline = DateTime.UtcNow.Add(timeout);
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if (await CountSinkRowsAsync(settings) >= expected)
                {
                    return;
                }

                await Task.Delay(500);
            }
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync();
            }
        }
    }

    private static Process StartConsumerChild(SoakSettings settings, int childSeconds)
    {
        var processPath = Environment.ProcessPath ?? "dotnet";
        var startInfo = new ProcessStartInfo(processPath)
        {
            UseShellExecute = false,
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            startInfo.ArgumentList.Add(typeof(SoakRunner).Assembly.Location);
        }

        startInfo.ArgumentList.Add("consume");
        startInfo.ArgumentList.Add(settings.IsPostgres ? "postgres" : "sqlserver");
        startInfo.ArgumentList.Add(childSeconds.ToString(CultureInfo.InvariantCulture));
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the consumer process.");
    }

    private static async Task<int> VerifyAsync(SoakSettings settings, int expected)
    {
        long total;
        long distinct;
        await using (var connection = await OpenAsync(settings))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = settings.IsPostgres
                ? $"""SELECT COUNT(*), COUNT(DISTINCT message_id) FROM "{settings.Schema}"."sink_rows";"""
                : $"""SELECT COUNT_BIG(*), COUNT_BIG(DISTINCT message_id) FROM [{settings.Schema}].[sink_rows];""";
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            total = reader.GetInt64(0);
            distinct = reader.GetInt64(1);
        }

        var ok = expected == 0 ? total == distinct : total == expected && distinct == expected;
        Console.WriteLine(
            $"Verify on {settings.Engine}: sink rows {total}, distinct messages {distinct}, expected {expected}: {(ok ? "PASS" : "FAIL")}");
        return ok ? 0 : 1;
    }

    private static async Task<long> CountSinkRowsAsync(SoakSettings settings)
    {
        await using var connection = await OpenAsync(settings);
        await using var command = connection.CreateCommand();
        command.CommandText = settings.IsPostgres
            ? $"""SELECT COUNT(*) FROM "{settings.Schema}"."sink_rows";"""
            : $"""SELECT COUNT(*) FROM [{settings.Schema}].[sink_rows];""";
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static ServiceProvider BuildConsumerProvider(SoakSettings settings)
    {
        IServiceProvider? provider = null;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(settings);
        ConfigureOnceGuard(services, settings);
        services.AddDbRelay(relay =>
        {
            ConfigureOutbox(relay, settings);
            relay.MapMessageType<SinkMessage>("soak.message");
            relay.UseDeliveryHandler((message, cancellationToken) =>
                DeliverAsync(message, cancellationToken, settings, provider!));
            relay.ConfigureDispatcher(dispatcher =>
            {
                dispatcher.LeaseDuration = TimeSpan.FromSeconds(65);
                dispatcher.PollingInterval = TimeSpan.FromMilliseconds(200);
                dispatcher.MaxConcurrency = 8;
            });
            relay.ConfigureRetry(retry =>
            {
                retry.MaxAttempts = 100;
                retry.InitialDelay = TimeSpan.FromMilliseconds(100);
                retry.MaxDelay = TimeSpan.FromSeconds(2);
            });
            relay.ConfigureMaintenance(m => m.CleanupEnabled = false);
        });

        var built = services.BuildServiceProvider();
        provider = built;
        return built;
    }

    private static async Task<DeliveryResult> DeliverAsync(
        OutboxMessage message,
        CancellationToken cancellationToken,
        SoakSettings settings,
        IServiceProvider provider)
    {
        var guard = provider.GetRequiredService<IOnceGuard>();

        await using var connection = await OpenAsync(settings, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // The first statement in the unit of work: the key and the business write commit together.
        var claim = await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("soak", message.Id.ToString("N")),
            cancellationToken);

        if (claim.Status == ClaimStatus.Claimed)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = settings.IsPostgres
                ? $"""INSERT INTO "{settings.Schema}"."sink_rows" (message_id) VALUES (@id);"""
                : $"""INSERT INTO [{settings.Schema}].[sink_rows] (message_id) VALUES (@id);""";
            var parameter = insert.CreateParameter();
            parameter.ParameterName = "@id";
            parameter.Value = message.Id;
            insert.Parameters.Add(parameter);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        // Widen the window between the commit and the acknowledgement so random kills force DbRelay to redeliver.
        await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        return DeliveryResult.Delivered();
    }

    private static void ConfigureOnceGuard(IServiceCollection services, SoakSettings settings)
    {
        services.AddOnceGuard(guard =>
        {
            if (settings.IsPostgres)
            {
                guard.UsePostgreSql(NpgsqlDataSource.Create(settings.ConnectionString), pg => pg.Schema = settings.Schema);
            }
            else
            {
                guard.UseSqlServer(settings.ConnectionString, sql => sql.Schema = settings.Schema);
            }
        });
    }

    private static void ConfigureOutbox(DbRelayBuilder relay, SoakSettings settings)
    {
        if (settings.IsPostgres)
        {
            relay.UsePostgreSql(settings.ConnectionString, pg =>
            {
                pg.Schema = settings.Schema;
                pg.TableName = "outbox";
            });
        }
        else
        {
            relay.UseSqlServer(settings.ConnectionString, sql =>
            {
                sql.Schema = settings.Schema;
                sql.TableName = "outbox";
            });
        }
    }

    private static async Task<DbConnection> OpenAsync(SoakSettings settings, CancellationToken cancellationToken = default)
    {
        DbConnection connection = settings.IsPostgres
            ? new NpgsqlConnection(settings.ConnectionString)
            : new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static int ParseInt(string[] args, int index, int fallback) =>
        args.Length > index ? int.Parse(args[index], CultureInfo.InvariantCulture) : fallback;

    private sealed class SoakSettings
    {
        private SoakSettings(bool isPostgres, string connectionString, string schema)
        {
            IsPostgres = isPostgres;
            ConnectionString = connectionString;
            Schema = schema;
        }

        public bool IsPostgres { get; }

        public string ConnectionString { get; }

        public string Schema { get; }

        public string Engine => IsPostgres ? "PostgreSQL" : "SQL Server";

        public static SoakSettings FromEngine(string engine)
        {
            var isPostgres = engine switch
            {
                "postgres" => true,
                "sqlserver" => false,
                _ => throw new ArgumentException($"Unknown engine '{engine}'. Use 'postgres' or 'sqlserver'."),
            };
            var connectionString = Environment.GetEnvironmentVariable(
                isPostgres ? "ONCEGUARD_SOAK_POSTGRES" : "ONCEGUARD_SOAK_SQLSERVER");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException(
                    $"Set {(isPostgres ? "ONCEGUARD_SOAK_POSTGRES" : "ONCEGUARD_SOAK_SQLSERVER")} to a test database connection string.");
            }

            var schema = Environment.GetEnvironmentVariable("ONCEGUARD_SOAK_SCHEMA");
            return new SoakSettings(isPostgres, connectionString, string.IsNullOrWhiteSpace(schema) ? "onceguard_soak" : schema);
        }
    }
}
