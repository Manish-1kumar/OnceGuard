using Npgsql;
using Testcontainers.PostgreSql;

namespace Leonix.OnceGuard.PostgreSql.Tests;

/// <summary>
/// One PostgreSQL server for the whole test run. Uses ONCEGUARD_TEST_POSTGRES when set (CI service container), otherwise
/// starts a Testcontainers PostgreSQL 17 container (local development). Returns null when neither is available.
/// </summary>
internal static class PostgreSqlTestServer
{
    private static readonly Lazy<Task<NpgsqlDataSource?>> DataSourceTask = new(StartAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    private static PostgreSqlContainer? _container;
    private static string? _connectionString;

    public static Task<NpgsqlDataSource?> GetDataSourceAsync() => DataSourceTask.Value;

    public static async Task<string?> GetConnectionStringAsync()
    {
        _ = await DataSourceTask.Value.ConfigureAwait(false);
        return _connectionString;
    }

    private static async Task<NpgsqlDataSource?> StartAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("ONCEGUARD_TEST_POSTGRES");
        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            _connectionString = connectionString;
            return NpgsqlDataSource.Create(connectionString);
        }

        try
        {
            _container = new PostgreSqlBuilder("postgres:17").Build();
            await _container.StartAsync().ConfigureAwait(false);
            _connectionString = _container.GetConnectionString();
            return NpgsqlDataSource.Create(_connectionString);
        }
        catch (Exception)
        {
            // Local development without Docker: the tests report themselves as skipped (never as passed).
            return null;
        }
    }
}
