using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Leonix.OnceGuard.SqlServer.Tests;

/// <summary>
/// One SQL Server for the whole test run. Uses ONCEGUARD_TEST_SQLSERVER when set (CI service container), otherwise starts
/// a Testcontainers SQL Server 2022 container (local development). Returns null when neither is available. The test
/// database has RCSI and snapshot isolation enabled so both modes are exercised.
/// </summary>
internal static class SqlServerTestServer
{
    private const string DatabaseName = "onceguard_tests";

    private static readonly Lazy<Task<string?>> ConnectionStringTask = new(
        StartAsync,
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static MsSqlContainer? _container;

    public static Task<string?> GetConnectionStringAsync() => ConnectionStringTask.Value;

    private static async Task<string?> StartAsync()
    {
        var configured = Environment.GetEnvironmentVariable("ONCEGUARD_TEST_SQLSERVER");
        if (string.IsNullOrWhiteSpace(configured))
        {
            try
            {
                _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
                await _container.StartAsync().ConfigureAwait(false);
                configured = _container.GetConnectionString();
            }
            catch (Exception)
            {
                // Local development without Docker: the tests report themselves as skipped (never as passed).
                return null;
            }
        }

        var builder = new SqlConnectionStringBuilder(configured);
        if (!string.Equals(builder.InitialCatalog, DatabaseName, StringComparison.OrdinalIgnoreCase))
        {
            var master = new SqlConnectionStringBuilder(builder.ConnectionString) { InitialCatalog = "master" };
            await using (var connection = new SqlConnection(master.ConnectionString))
            {
                await connection.OpenAsync().ConfigureAwait(false);
                await using var create = connection.CreateCommand();
                create.CommandText = $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];";
                await create.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            builder.InitialCatalog = DatabaseName;
        }

        await EnableSnapshotOptionsAsync(builder.ConnectionString).ConfigureAwait(false);
        return builder.ConnectionString;
    }

    private static async Task EnableSnapshotOptionsAsync(string connectionString)
    {
        var master = new SqlConnectionStringBuilder(connectionString) { InitialCatalog = "master" };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        await using (var allow = connection.CreateCommand())
        {
            allow.CommandText = $"ALTER DATABASE [{DatabaseName}] SET ALLOW_SNAPSHOT_ISOLATION ON;";
            await allow.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        var rcsiOff = string.Equals(
            Environment.GetEnvironmentVariable("ONCEGUARD_TEST_SQLSERVER_RCSI"),
            "off",
            StringComparison.OrdinalIgnoreCase);

        await using (var rcsi = connection.CreateCommand())
        {
            rcsi.CommandText = rcsiOff
                ? $"ALTER DATABASE [{DatabaseName}] SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE;"
                : $"ALTER DATABASE [{DatabaseName}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;";
            await rcsi.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }
}
