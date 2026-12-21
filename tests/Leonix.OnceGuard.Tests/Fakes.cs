using System.Collections;
using System.Data;
using System.Data.Common;
using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard.Tests;

internal sealed class FakeStore : IOnceGuardStore, IOnceGuardSchemaManager
{
    public StoreClaimOutcome Outcome { get; set; } = new(true, null, default);

    public StoreClaim? LastClaim { get; private set; }

    public int PurgeResult { get; set; }

    public int PurgeCalls { get; private set; }

    public Exception? ValidationException { get; set; }

    public bool EnsureCalled { get; private set; }

    public void ValidateCallerResources(DbConnection connection, DbTransaction transaction)
    {
        if (ValidationException is not null)
        {
            throw ValidationException;
        }
    }

    public ValueTask<StoreClaimOutcome> TryClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreClaim claim,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastClaim = claim;
        return ValueTask.FromResult(Outcome);
    }

    public Task<int> PurgeExpiredAsync(int maxCount, CancellationToken cancellationToken)
    {
        PurgeCalls++;
        return Task.FromResult(PurgeResult);
    }

    public Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        EnsureCalled = true;
        return Task.CompletedTask;
    }

    public string GetCreateScript() => "-- fake";
}

internal sealed class FakeLeaseStore : IOnceGuardLeaseStore
{
    public StoreLeaseOutcome Outcome { get; set; } = new(true, false, null, DateTimeOffset.UnixEpoch, null);

    public StoreLease? LastLease { get; private set; }

    public bool CompleteResult { get; set; } = true;

    public bool ReleaseResult { get; set; } = true;

    public int CompleteCalls { get; private set; }

    public int ReleaseCalls { get; private set; }

    public void ValidateCallerResources(DbConnection connection, DbTransaction transaction)
    {
    }

    public ValueTask<StoreLeaseOutcome> TryAcquireLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreLease lease,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastLease = lease;
        return ValueTask.FromResult(Outcome);
    }

    public ValueTask<bool> CompleteLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        string value,
        Guid lockToken,
        ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken)
    {
        CompleteCalls++;
        return ValueTask.FromResult(CompleteResult);
    }

    public ValueTask<bool> ReleaseLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        string value,
        Guid lockToken,
        CancellationToken cancellationToken)
    {
        ReleaseCalls++;
        return ValueTask.FromResult(ReleaseResult);
    }
}

internal sealed class FakeDbConnection : DbConnection
{
    private ConnectionState _state = ConnectionState.Open;

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "1.0";

    public override ConnectionState State => _state;

    public void SetState(ConnectionState state) => _state = state;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close() => _state = ConnectionState.Closed;

    public override void Open() => _state = ConnectionState.Open;

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new FakeDbTransaction(this, isolationLevel);

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

internal sealed class FakeDbTransaction : DbTransaction
{
    private readonly FakeDbConnection _connection;

    public FakeDbTransaction(FakeDbConnection connection, IsolationLevel isolationLevel)
    {
        _connection = connection;
        IsolationLevel = isolationLevel;
    }

    public bool IsCompleted { get; private set; }

    public override IsolationLevel IsolationLevel { get; }

    protected override DbConnection? DbConnection => IsCompleted ? null : _connection;

    public override void Commit() => IsCompleted = true;

    public override void Rollback() => IsCompleted = true;
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Messages.Add(formatter(state, exception));
    }
}

internal static class TestGuardFactory
{
    public static (GuardService Guard, FakeStore Store, CapturingLogger<GuardService> Logger) Create(OnceGuardOptions? options = null)
    {
        var store = new FakeStore();
        var logger = new CapturingLogger<GuardService>();
        var guard = new GuardService(store, options ?? new OnceGuardOptions(), logger);
        return (guard, store, logger);
    }

    public static async Task<(FakeDbConnection Connection, FakeDbTransaction Transaction)> OpenAsync()
    {
        var connection = new FakeDbConnection();
        var transaction = await connection.BeginTransactionAsync();
        return (connection, (FakeDbTransaction)transaction);
    }
}
