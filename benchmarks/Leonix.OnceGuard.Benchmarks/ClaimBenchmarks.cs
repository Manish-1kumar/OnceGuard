using System.Data.Common;
using System.Globalization;
using BenchmarkDotNet.Attributes;
using Leonix.OnceGuard.PostgreSql;
using Leonix.OnceGuard.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Leonix.OnceGuard.Benchmarks;

/// <summary>
/// Micro-benchmarks against a real database: B1 claim latency (first claim and duplicate), B2 overhead against the same
/// business transaction without OnceGuard, and B5 allocations per claim (MemoryDiagnoser).
/// Results must publish with the machine, database version and date.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public sealed class ClaimBenchmarks : IAsyncDisposable
{
    private const string BusinessTable = "bench_business";
    private const string SeedKey = "seed";

    private ServiceProvider _provider = null!;
    private string _connectionString = null!;
    private string _schema = null!;
    private bool _isPostgres;
    private int _counter;
    private long _businessId;

    [Params("PostgreSql", "SqlServer")]
    public string Engine { get; set; } = "PostgreSql";

    [GlobalSetup]
    public async Task SetupAsync()
    {
        _isPostgres = Engine == "PostgreSql";
        _connectionString = Environment.GetEnvironmentVariable(
            _isPostgres ? "ONCEGUARD_BENCH_POSTGRES" : "ONCEGUARD_BENCH_SQLSERVER")
            ?? throw new InvalidOperationException(
                $"Set {(_isPostgres ? "ONCEGUARD_BENCH_POSTGRES" : "ONCEGUARD_BENCH_SQLSERVER")} to a test database connection string.");

        _schema = "og_bench_" + Guid.NewGuid().ToString("N")[..8];
        var services = new ServiceCollection();
        services.AddLogging();
        if (_isPostgres)
        {
            var dataSource = NpgsqlDataSource.Create(_connectionString);
            services.AddOnceGuard(guard => guard.UsePostgreSql(dataSource, pg => pg.Schema = _schema));
        }
        else
        {
            services.AddOnceGuard(guard => guard.UseSqlServer(_connectionString, sql => sql.Schema = _schema));
        }

        _provider = services.BuildServiceProvider();
        await _provider.GetRequiredService<IOnceGuardSchemaManager>().EnsureCreatedAsync();

        await using (var connection = await OpenAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = _isPostgres
                ? $"CREATE TABLE \"{_schema}\".\"{BusinessTable}\" (id bigserial PRIMARY KEY, value integer NOT NULL);"
                : $"CREATE TABLE [{_schema}].[{BusinessTable}] (id bigint IDENTITY(1,1) PRIMARY KEY, value integer NOT NULL);";
            await command.ExecuteNonQueryAsync();
        }

        // A committed key for the duplicate benchmark.
        await using (var connection = await OpenAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var guard = _provider.GetRequiredService<IOnceGuard>();
            await guard.TryClaimAsync(transaction, new IdempotencyKey("bench", SeedKey));
            await transaction.CommitAsync();
        }
    }

    [GlobalCleanup]
    public async Task CleanupAsync()
    {
        await _provider.DisposeAsync();
        await using var connection = await OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = _isPostgres
            ? $"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE;"
            : $"""
               DROP TABLE IF EXISTS [{_schema}].[{BusinessTable}];
               DROP TABLE IF EXISTS [{_schema}].[processed_keys_leases];
               DROP TABLE IF EXISTS [{_schema}].[processed_keys];
               DROP SCHEMA IF EXISTS [{_schema}];
               """;
        await command.ExecuteNonQueryAsync();
    }

    [Benchmark(Description = "B1 first claim (new key, rollback)")]
    public async Task FirstClaimAsync()
    {
        var guard = _provider.GetRequiredService<IOnceGuard>();
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var key = new IdempotencyKey("bench", "new-" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture));
        await guard.TryClaimAsync(transaction, key);
        await transaction.RollbackAsync();
    }

    [Benchmark(Description = "B1 duplicate claim (existing key, rollback)")]
    public async Task DuplicateClaimAsync()
    {
        var guard = _provider.GetRequiredService<IOnceGuard>();
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await guard.TryClaimAsync(transaction, new IdempotencyKey("bench", SeedKey));
        await transaction.RollbackAsync();
    }

    [Benchmark(Description = "B2 business transaction without OnceGuard")]
    public async Task BusinessTransactionWithoutGuardAsync()
    {
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await InsertBusinessRowAsync(connection, transaction);
        await transaction.CommitAsync();
    }

    [Benchmark(Description = "B2 business transaction with a claim")]
    public async Task BusinessTransactionWithClaimAsync()
    {
        var guard = _provider.GetRequiredService<IOnceGuard>();
        await using var connection = await OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var key = new IdempotencyKey("bench", "tx-" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture));
        await guard.TryClaimAsync(transaction, key);
        await InsertBusinessRowAsync(connection, transaction);
        await transaction.CommitAsync();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<DbConnection> OpenAsync()
    {
        DbConnection connection = _isPostgres
            ? new NpgsqlConnection(_connectionString)
            : new SqlConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private async Task InsertBusinessRowAsync(DbConnection connection, DbTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = _isPostgres
            ? $"INSERT INTO \"{_schema}\".\"{BusinessTable}\" (value) VALUES (@value);"
            : $"INSERT INTO [{_schema}].[{BusinessTable}] (value) VALUES (@value);";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@value";
        parameter.Value = (int)(Interlocked.Increment(ref _businessId) % int.MaxValue);
        command.Parameters.Add(parameter);
        await command.ExecuteNonQueryAsync();
    }
}
