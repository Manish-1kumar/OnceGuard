using Leonix.OnceGuard.Storage.Conformance;
using Microsoft.Extensions.DependencyInjection;

namespace Leonix.OnceGuard.PostgreSql.Tests;

public sealed class PostgreSqlOptionsTests
{
    private static Npgsql.NpgsqlDataSource DummyDataSource() =>
        Npgsql.NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Username=x;Database=x");

    [Theory]
    [InlineData("")]
    [InlineData("with space")]
    [InlineData("quote\"name")]
    [InlineData("semi;colon")]
    [InlineData("1starts_with_digit")]
    [InlineData("dash-name")]
    [InlineData("this_name_is_far_too_long_for_a_postgresql_identifier_and_exceeds_63")]
    public void InvalidSchema_IsRejected(string schema)
    {
        var services = new ServiceCollection();
        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddOnceGuard(guard => guard.UsePostgreSql(DummyDataSource(), pg => pg.Schema = schema)));
        Assert.Equal("Schema", ex.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad name")]
    [InlineData("x; DROP TABLE onceguard.processed_keys; --")]
    [InlineData("this_table_name_is_far_too_long_for_a_postgresql_identifier_and_exceeds_63")]
    public void InvalidTableName_IsRejected(string tableName)
    {
        var services = new ServiceCollection();
        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddOnceGuard(guard => guard.UsePostgreSql(DummyDataSource(), pg => pg.TableName = tableName)));
        Assert.Equal("TableName", ex.ParamName);
    }

    [Fact]
    public void InvalidCommandTimeout_IsRejected()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddOnceGuard(guard => guard.UsePostgreSql(DummyDataSource(), pg => pg.CommandTimeout = TimeSpan.Zero)));
    }
}

/// <summary>PostgreSQL-specific checks: transaction pairing, session settings, long identifiers, isolation levels.</summary>
public sealed class PostgreSqlProviderTests : IAsyncLifetime
{
    private PostgreSqlTestContext _context = null!;

    public async ValueTask InitializeAsync()
    {
        var dataSource = await PostgreSqlTestServer.GetDataSourceAsync();
        if (dataSource is null)
        {
            Assert.Skip("No PostgreSQL server available. Set ONCEGUARD_TEST_POSTGRES or start Docker for Testcontainers.");
        }

        _context = await PostgreSqlTestContext.CreateAsync(dataSource!);
    }

    public async ValueTask DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync();
        }
    }

    [Fact]
    public async Task T13_WrappedTransaction_IsNotSupported()
    {
        await using var connection = await _context.OpenConnectionAsync();
        await using var innerTransaction = await connection.BeginTransactionAsync();
        await using var wrapped = new WrappedTransaction(connection, innerTransaction);

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await _context.Guard.TryClaimAsync(wrapped, new IdempotencyKey("t13", "key-1")));
    }

    [Fact]
    public async Task T16_CallerSessionSettingsAreUnchanged()
    {
        await using var connection = await _context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using (var set = connection.CreateCommand())
        {
            set.Transaction = transaction;
            set.CommandText = "SET LOCAL lock_timeout = '7s';";
            await set.ExecuteNonQueryAsync();
        }

        var claim = await _context.Guard.TryClaimAsync(transaction, new IdempotencyKey("t16", "key-1"));
        Assert.Equal(ClaimStatus.Claimed, claim.Status);

        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SHOW lock_timeout;";
            Assert.Equal("7s", (string?)await check.ExecuteScalarAsync());
        }

        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SHOW transaction_isolation;";
            Assert.Equal("read committed", (string?)await check.ExecuteScalarAsync());
        }

        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task T12_LongSchemaAndTableNames_FitIdentifierLimit()
    {
        var dataSource = _context.DataSource;
        var longSchema = "og_" + new string('a', 60);
        var longTable = "og_" + new string('b', 58) + "_t";
        var services = new ServiceCollection();
        services.AddOnceGuard(guard => guard.UsePostgreSql(dataSource, pg =>
        {
            pg.Schema = longSchema;
            pg.TableName = longTable;
        }));
        await using var provider = services.BuildServiceProvider();

        try
        {
            var schemaManager = provider.GetRequiredService<IOnceGuardSchemaManager>();
            await schemaManager.EnsureCreatedAsync();
            await schemaManager.EnsureCreatedAsync();

            var script = schemaManager.GetCreateScript();
            Assert.Contains("PRIMARY KEY", script, StringComparison.Ordinal);

            await using var connection = await dataSource.OpenConnectionAsync();
            await using var cleanup = connection.CreateCommand();
            cleanup.CommandText = $"DROP SCHEMA IF EXISTS \"{longSchema}\" CASCADE;";
            await cleanup.ExecuteNonQueryAsync();
        }
        catch
        {
            await using var connection = await dataSource.OpenConnectionAsync();
            await using var cleanup = connection.CreateCommand();
            cleanup.CommandText = $"DROP SCHEMA IF EXISTS \"{longSchema}\" CASCADE;";
            await cleanup.ExecuteNonQueryAsync();
            throw;
        }
    }

    /// <summary>T15: a child process claims, writes and is killed before commit. No key and no business row remain.</summary>
    [Fact]
    public async Task T15_KilledBeforeCommit_LeavesNoKeyAndNoBusinessRow()
    {
        await _context.EnsureBusinessTableAsync();
        var connectionString = await PostgreSqlTestServer.GetConnectionStringAsync();
        Assert.NotNull(connectionString);
        var key = new IdempotencyKey("t15", "key-1");

        await CrashWorkerRunner.RunAndKillAsync("postgres", connectionString!, _context.SchemaName, key);

        Assert.Equal(0, await _context.CountBusinessRowsAsync());

        await using var connection = await _context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
        var claim = await _context.Guard.TryClaimAsync(transaction, key);
        Assert.Equal(ClaimStatus.Claimed, claim.Status);
        await transaction.CommitAsync();
    }

    [Theory]
    [InlineData(System.Data.IsolationLevel.ReadCommitted)]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task T8_SequentialClaims_WorkAtIsolationLevel(System.Data.IsolationLevel isolationLevel)
    {
        var key = new IdempotencyKey("t8", isolationLevel.ToString());

        await using (var connection = await _context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(isolationLevel))
        {
            var first = await _context.Guard.TryClaimAsync(transaction, key);
            Assert.Equal(ClaimStatus.Claimed, first.Status);
            await transaction.CommitAsync();
        }

        await using (var connection = await _context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(isolationLevel))
        {
            var second = await _context.Guard.TryClaimAsync(transaction, key);
            Assert.Equal(ClaimStatus.Duplicate, second.Status);
            await transaction.CommitAsync();
        }
    }

    /// <summary>T8: under REPEATABLE READ and SERIALIZABLE, a concurrent claim of the same key raises 40001.</summary>
    [Theory]
    [InlineData(System.Data.IsolationLevel.RepeatableRead)]
    [InlineData(System.Data.IsolationLevel.Serializable)]
    public async Task T8_ConcurrentSameKeyClaim_RaisesSerializationFailure(System.Data.IsolationLevel isolationLevel)
    {
        var key = new IdempotencyKey("t8-concurrent", isolationLevel.ToString());

        await using var connection1 = await _context.OpenConnectionAsync();
        await using var connection2 = await _context.OpenConnectionAsync();
        await using var transaction1 = await connection1.BeginTransactionAsync(isolationLevel);
        await using var transaction2 = await connection2.BeginTransactionAsync(isolationLevel);

        var first = await _context.Guard.TryClaimAsync(transaction1, key);
        Assert.Equal(ClaimStatus.Claimed, first.Status);

        var secondTask = _context.Guard.TryClaimAsync(transaction2, key).AsTask();
        await Task.Delay(400);
        Assert.False(secondTask.IsCompleted, "The second claim must wait for the first transaction to end.");

        await transaction1.CommitAsync();

        var ex = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => secondTask);
        Assert.Equal("40001", ex.SqlState);
        await transaction2.RollbackAsync();
    }

    private sealed class WrappedTransaction : System.Data.Common.DbTransaction
    {
        private readonly System.Data.Common.DbTransaction _inner;

        public WrappedTransaction(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction inner)
        {
            WrappedConnection = new WrappedConnection(connection);
            _inner = inner;
        }

        public override System.Data.IsolationLevel IsolationLevel => _inner.IsolationLevel;

        public System.Data.Common.DbConnection WrappedConnection { get; }

        protected override System.Data.Common.DbConnection? DbConnection => WrappedConnection;

        public override void Commit() => _inner.Commit();

        public override void Rollback() => _inner.Rollback();
    }

    private sealed class WrappedConnection : System.Data.Common.DbConnection
    {
        private readonly System.Data.Common.DbConnection _inner;

        public WrappedConnection(System.Data.Common.DbConnection inner) => _inner = inner;

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get => _inner.ConnectionString; set => _inner.ConnectionString = value; }

        public override string Database => _inner.Database;

        public override string DataSource => _inner.DataSource;

        public override string ServerVersion => _inner.ServerVersion;

        public override System.Data.ConnectionState State => _inner.State;

        public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);

        public override void Close() => _inner.Close();

        public override void Open() => _inner.Open();

        protected override System.Data.Common.DbTransaction BeginDbTransaction(System.Data.IsolationLevel isolationLevel)
            => throw new NotSupportedException();

        protected override System.Data.Common.DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
