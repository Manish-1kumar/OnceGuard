using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Leonix.OnceGuard.Storage.Conformance;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Leonix.OnceGuard.SqlServer.Tests;

public sealed class SqlServerOptionsTests
{
    private const string DummyConnectionString = "Server=127.0.0.1,1;Database=x;User ID=x;Password=x;TrustServerCertificate=true";

    [Theory]
    [InlineData("")]
    [InlineData("with space")]
    [InlineData("bracket]name")]
    [InlineData("semi;colon")]
    [InlineData("1starts_with_digit")]
    [InlineData("dash-name")]
    [InlineData("long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier")]
    public void InvalidSchema_IsRejected(string schema)
    {
        var services = new ServiceCollection();
        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddOnceGuard(guard => guard.UseSqlServer(DummyConnectionString, sql => sql.Schema = schema)));
        Assert.Equal("Schema", ex.ParamName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad name")]
    [InlineData("x; DROP TABLE onceguard.processed_keys; --")]
    [InlineData("long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_long_identifier_t")]
    public void InvalidTableName_IsRejected(string tableName)
    {
        var services = new ServiceCollection();
        var ex = Assert.Throws<ArgumentException>(() =>
            services.AddOnceGuard(guard => guard.UseSqlServer(DummyConnectionString, sql => sql.TableName = tableName)));
        Assert.Equal("TableName", ex.ParamName);
    }

    [Fact]
    public void InvalidCommandTimeout_IsRejected()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddOnceGuard(guard => guard.UseSqlServer(DummyConnectionString, sql => sql.CommandTimeout = TimeSpan.Zero)));
    }

    [Fact]
    public void EmptyConnectionString_IsRejected()
    {
        var services = new ServiceCollection();
        Assert.ThrowsAny<ArgumentException>(() =>
            services.AddOnceGuard(guard => guard.UseSqlServer("   ")));
    }
}

/// <summary>
/// SQL Server-specific checks: XACT_ABORT (T7), isolation levels (T8), long identifiers (T12), wrapped transaction and
/// session settings (T13, T16), and the crash child process (T15).
/// </summary>
public sealed class SqlServerProviderTests : IAsyncLifetime
{
    private SqlServerTestContext _context = null!;

    public async ValueTask InitializeAsync()
    {
        var connectionString = await SqlServerTestServer.GetConnectionStringAsync();
        if (connectionString is null)
        {
            Assert.Skip("No SQL Server available. Set ONCEGUARD_TEST_SQLSERVER or start Docker for Testcontainers.");
        }

        _context = await SqlServerTestContext.CreateAsync(connectionString!);
    }

    public async ValueTask DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync();
        }
    }

    /// <summary>T7: with XACT_ABORT ON, a duplicate leaves the caller's transaction open and committable.</summary>
    [Fact]
    public async Task T7_XactAbortOn_DuplicateLeavesTransactionCommittable()
    {
        await _context.EnsureBusinessTableAsync();
        var key = new IdempotencyKey("t7", "key-1");
        await ClaimAndCommitAsync(key);

        await using var connection = await _context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, "SET XACT_ABORT ON;");

        var duplicate = await _context.Guard.TryClaimAsync(transaction, key);
        Assert.Equal(ClaimStatus.Duplicate, duplicate.Status);

        // The transaction is not doomed: XACT_STATE() is 1 and a business write commits.
        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT XACT_STATE();";
            Assert.Equal(1, Convert.ToInt32(await check.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }

        await ExecuteAsync(
            connection,
            transaction,
            $"INSERT INTO [{_context.SchemaName}].[business_rows] (key_index) VALUES (4242);");
        await transaction.CommitAsync();
        Assert.Equal(1, await _context.CountBusinessRowsAsync());
    }

    /// <summary>T8: sequential claims work under RCSI (READ COMMITTED) and SNAPSHOT isolation.</summary>
    [Theory]
    [InlineData(IsolationLevel.ReadCommitted)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task T8_SequentialClaims_WorkAtIsolationLevel(IsolationLevel isolationLevel)
    {
        var key = new IdempotencyKey("t8", isolationLevel.ToString());

        await using (var connection = await _context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(isolationLevel))
        {
            Assert.Equal(ClaimStatus.Claimed, (await _context.Guard.TryClaimAsync(transaction, key)).Status);
            await transaction.CommitAsync();
        }

        await using (var connection = await _context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(isolationLevel))
        {
            Assert.Equal(ClaimStatus.Duplicate, (await _context.Guard.TryClaimAsync(transaction, key)).Status);
            await transaction.CommitAsync();
        }
    }

    /// <summary>T8: under SNAPSHOT, a concurrent expired takeover raises update conflict 3960.</summary>
    [Fact]
    public async Task T8_SnapshotConcurrentExpiredTakeover_RaisesUpdateConflict()
    {
        var key = new IdempotencyKey("t8-snapshot", "key-1");
        await ClaimAndCommitAsync(key);
        await _context.ExpireKeyAsync(key.Scope, key.Value);

        await using var connection1 = await _context.OpenConnectionAsync();
        await using var connection2 = await _context.OpenConnectionAsync();
        await using var transaction1 = await connection1.BeginTransactionAsync(IsolationLevel.Snapshot);
        await using var transaction2 = await connection2.BeginTransactionAsync(IsolationLevel.Snapshot);

        var first = await _context.Guard.TryClaimAsync(transaction1, key);
        Assert.Equal(ClaimStatus.Claimed, first.Status);

        var secondTask = _context.Guard.TryClaimAsync(transaction2, key).AsTask();
        await Task.Delay(400);
        Assert.False(secondTask.IsCompleted, "The second takeover must wait for the first transaction to end.");

        await transaction1.CommitAsync();

        var ex = await Assert.ThrowsAsync<SqlException>(() => secondTask);
        Assert.Equal(3960, ex.Number);
        await transaction2.RollbackAsync();
    }

    /// <summary>T15: a child process claims, writes and is killed before commit. No key and no business row remain.</summary>
    [Fact]
    public async Task T15_KilledBeforeCommit_LeavesNoKeyAndNoBusinessRow()
    {
        await _context.EnsureBusinessTableAsync();
        var key = new IdempotencyKey("t15", "key-1");

        await CrashWorkerRunner.RunAndKillAsync("sqlserver", _context.ConnectionString, _context.SchemaName, key);

        Assert.Equal(0, await _context.CountBusinessRowsAsync());

        await using var connection = await _context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var claim = await _context.Guard.TryClaimAsync(transaction, key);
        Assert.Equal(ClaimStatus.Claimed, claim.Status);
        await transaction.CommitAsync();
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

    /// <summary>T16: the caller's session settings (lock timeout, isolation level) are unchanged after a claim.</summary>
    [Fact]
    public async Task T16_CallerSessionSettingsAreUnchanged()
    {
        await using var connection = await _context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, "SET LOCK_TIMEOUT 7000;");

        var claim = await _context.Guard.TryClaimAsync(transaction, new IdempotencyKey("t16", "key-1"));
        Assert.Equal(ClaimStatus.Claimed, claim.Status);

        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT @@LOCK_TIMEOUT;";
            Assert.Equal(7000, Convert.ToInt32(await check.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }

        await using (var check = connection.CreateCommand())
        {
            check.Transaction = transaction;
            check.CommandText = "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
            Assert.Equal(
                2, // READ COMMITTED
                Convert.ToInt32(await check.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }

        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task T12_LongSchemaAndTableNames_FitIdentifierLimit()
    {
        var connectionString = _context.ConnectionString;
        var longName = "og_" + new string('a', 120);
        var services = new ServiceCollection();
        services.AddOnceGuard(guard => guard.UseSqlServer(connectionString, sql =>
        {
            sql.Schema = longName;
            sql.TableName = longName + "_t";
        }));
        await using var provider = services.BuildServiceProvider();

        try
        {
            var schemaManager = provider.GetRequiredService<IOnceGuardSchemaManager>();
            await schemaManager.EnsureCreatedAsync();
            await schemaManager.EnsureCreatedAsync();

            var script = schemaManager.GetCreateScript();
            Assert.Contains("PRIMARY KEY", script, StringComparison.Ordinal);
        }
        finally
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var cleanup = connection.CreateCommand();
            cleanup.CommandText = $"""
                DECLARE @sql nvarchar(max) = N'';
                SELECT @sql += N'DROP TABLE ' + QUOTENAME(SCHEMA_NAME(schema_id)) + N'.' + QUOTENAME(name) + N';'
                FROM sys.tables
                WHERE schema_id = SCHEMA_ID(N'{longName}');
                EXEC sp_executesql @sql;
                DROP SCHEMA IF EXISTS [{longName}];
                """;
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private async Task ClaimAndCommitAsync(IdempotencyKey key)
    {
        await using var connection = await _context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        Assert.Equal(ClaimStatus.Claimed, (await _context.Guard.TryClaimAsync(transaction, key)).Status);
        await transaction.CommitAsync();
    }

    private static async Task ExecuteAsync(DbConnection connection, DbTransaction transaction, string sql)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class WrappedTransaction : DbTransaction
    {
        private readonly DbTransaction _inner;

        public WrappedTransaction(DbConnection connection, DbTransaction inner)
        {
            WrappedConnection = new WrappedConnection(connection);
            _inner = inner;
        }

        public override IsolationLevel IsolationLevel => _inner.IsolationLevel;

        public DbConnection WrappedConnection { get; }

        protected override DbConnection? DbConnection => WrappedConnection;

        public override void Commit() => _inner.Commit();

        public override void Rollback() => _inner.Rollback();
    }

    private sealed class WrappedConnection : DbConnection
    {
        private readonly DbConnection _inner;

        public WrappedConnection(DbConnection inner) => _inner = inner;

        [AllowNull]
        public override string ConnectionString { get => _inner.ConnectionString; set => _inner.ConnectionString = value; }

        public override string Database => _inner.Database;

        public override string DataSource => _inner.DataSource;

        public override string ServerVersion => _inner.ServerVersion;

        public override ConnectionState State => _inner.State;

        public override void ChangeDatabase(string databaseName) => _inner.ChangeDatabase(databaseName);

        public override void Close() => _inner.Close();

        public override void Open() => _inner.Open();

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
            => throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }
}
