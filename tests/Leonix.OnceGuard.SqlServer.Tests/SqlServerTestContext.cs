using System.Data.Common;
using System.Globalization;
using Leonix.OnceGuard.Storage;
using Leonix.OnceGuard.Storage.Conformance;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard.SqlServer.Tests;

/// <summary>A fresh schema per test, wired through DI exactly as an application would.</summary>
internal sealed class SqlServerTestContext : OnceGuardTestContext
{
    private readonly string _connectionString;
    private readonly ServiceProvider _provider;
    private readonly string _schema;

    private SqlServerTestContext(string connectionString, ServiceProvider provider, string schema)
    {
        _connectionString = connectionString;
        _provider = provider;
        _schema = schema;
    }

    public string SchemaName => _schema;

    public string ConnectionString => _connectionString;

    public override IOnceGuard Guard => _provider.GetRequiredService<IOnceGuard>();

    public override IOnceGuardMaintenance Maintenance => _provider.GetRequiredService<IOnceGuardMaintenance>();

    public override IOnceGuardSchemaManager Schema => _provider.GetRequiredService<IOnceGuardSchemaManager>();

    public override IOnceGuardLeases Leases => _provider.GetRequiredService<IOnceGuardLeases>();

    public static async Task<SqlServerTestContext> CreateAsync(string connectionString)
    {
        var schema = "og_" + Guid.NewGuid().ToString("N")[..12];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOnceGuard(guard => guard.UseSqlServer(connectionString, sql => sql.Schema = schema));
        var provider = services.BuildServiceProvider();
        var context = new SqlServerTestContext(connectionString, provider, schema);
        await context.Schema.EnsureCreatedAsync();
        return context;
    }

    private string Table(string table) => $"[{_schema}].[{table}]";

    public override async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    public override async Task ExpireKeyAsync(string scope, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {Table("processed_keys")}
            SET expires_at = DATEADD(SECOND, -1, SYSDATETIMEOFFSET())
            WHERE [scope] = @scope AND [key] = @value;
            """;
        command.Parameters.Add(new SqlParameter("@scope", scope));
        command.Parameters.Add(new SqlParameter("@value", value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task ExpireLeaseAsync(string scope, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {Table("processed_keys_leases")}
            SET locked_until = DATEADD(SECOND, -1, SYSDATETIMEOFFSET())
            WHERE [scope] = @scope AND [key] = @value;
            """;
        command.Parameters.Add(new SqlParameter("@scope", scope));
        command.Parameters.Add(new SqlParameter("@value", value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task LockKeyRowAsync(
        DbTransaction transaction,
        string scope,
        string value,
        CancellationToken cancellationToken = default)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT [scope] FROM {Table("processed_keys")} WITH (UPDLOCK, ROWLOCK)
            WHERE [scope] = @scope AND [key] = @value;
            """;
        command.Parameters.Add(new SqlParameter("@scope", scope));
        command.Parameters.Add(new SqlParameter("@value", value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
        }
    }

    public override async Task EnsureBusinessTableAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            IF OBJECT_ID(N'{Table("business_rows")}', N'U') IS NULL
            CREATE TABLE {Table("business_rows")} (key_index int NOT NULL PRIMARY KEY);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task WriteBusinessRowAsync(
        DbTransaction transaction,
        int keyIndex,
        CancellationToken cancellationToken = default)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {Table("business_rows")} (key_index) VALUES (@keyIndex);";
        command.Parameters.Add(new SqlParameter("@keyIndex", keyIndex));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task<int> CountBusinessRowsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {Table("business_rows")};";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    public override async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync().ConfigureAwait(false);
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DROP TABLE IF EXISTS {Table("business_rows")};
            DROP TABLE IF EXISTS {Table("processed_keys_leases")};
            DROP TABLE IF EXISTS {Table("processed_keys")};
            DROP SCHEMA IF EXISTS [{_schema}];
            """;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
