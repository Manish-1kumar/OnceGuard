using System.Data;
using System.Data.Common;
using Leonix.OnceGuard.Storage;
using Leonix.OnceGuard.Storage.Conformance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Leonix.OnceGuard.PostgreSql.Tests;

/// <summary>A fresh schema per test, wired through DI exactly as an application would.</summary>
internal sealed class PostgreSqlTestContext : OnceGuardTestContext
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly ServiceProvider _provider;
    private readonly string _schema;

    private PostgreSqlTestContext(NpgsqlDataSource dataSource, ServiceProvider provider, string schema)
    {
        _dataSource = dataSource;
        _provider = provider;
        _schema = schema;
    }

    public string SchemaName => _schema;

    public override IOnceGuard Guard => _provider.GetRequiredService<IOnceGuard>();

    public override IOnceGuardMaintenance Maintenance => _provider.GetRequiredService<IOnceGuardMaintenance>();

    public override IOnceGuardSchemaManager Schema => _provider.GetRequiredService<IOnceGuardSchemaManager>();

    public override IOnceGuardLeases Leases => _provider.GetRequiredService<IOnceGuardLeases>();

    public NpgsqlDataSource DataSource => _dataSource;

    public static async Task<PostgreSqlTestContext> CreateAsync(NpgsqlDataSource dataSource)
    {
        var schema = "og_" + Guid.NewGuid().ToString("N")[..12];
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOnceGuard(guard => guard.UsePostgreSql(dataSource, pg => pg.Schema = schema));
        var provider = services.BuildServiceProvider();
        var context = new PostgreSqlTestContext(dataSource, provider, schema);
        await context.Schema.EnsureCreatedAsync();
        return context;
    }

    private static string Table(string schema, string table) => $"\"{schema}\".\"{table}\"";

    public override async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        => await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

    public override async Task ExpireKeyAsync(string scope, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {Table(_schema, "processed_keys")}
            SET expires_at = statement_timestamp() - interval '1 second'
            WHERE scope = @scope AND key = @value;
            """;
        command.Parameters.Add(new NpgsqlParameter("scope", scope));
        command.Parameters.Add(new NpgsqlParameter("value", value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task ExpireLeaseAsync(string scope, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            UPDATE {Table(_schema, "processed_keys_leases")}
            SET locked_until = statement_timestamp() - interval '1 second'
            WHERE scope = @scope AND key = @value;
            """;
        command.Parameters.Add(new NpgsqlParameter("scope", scope));
        command.Parameters.Add(new NpgsqlParameter("value", value));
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
            SELECT scope FROM {Table(_schema, "processed_keys")}
            WHERE scope = @scope AND key = @value
            FOR UPDATE;
            """;
        command.Parameters.Add(new NpgsqlParameter("scope", scope));
        command.Parameters.Add(new NpgsqlParameter("value", value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
        }
    }

    public override async Task EnsureBusinessTableAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            CREATE TABLE IF NOT EXISTS {Table(_schema, "business_rows")} (
                key_index integer NOT NULL PRIMARY KEY
            );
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
        command.CommandText = $"INSERT INTO {Table(_schema, "business_rows")} (key_index) VALUES (@keyIndex);";
        command.Parameters.Add(new NpgsqlParameter("keyIndex", keyIndex));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task<int> CountBusinessRowsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {Table(_schema, "business_rows")};";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    public override async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync().ConfigureAwait(false);
        await using var connection = await _dataSource.OpenConnectionAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE;";
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
