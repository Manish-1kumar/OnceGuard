using System.Data.Common;

namespace Leonix.OnceGuard.Storage.Conformance;

/// <summary>
/// Per-test provider context. Every test gets a fresh store (a new schema or database) created by the provider's conformance
/// test class.
/// </summary>
public abstract class OnceGuardTestContext : IAsyncDisposable
{
    /// <summary>A guard configured for this context's store.</summary>
    public abstract IOnceGuard Guard { get; }

    /// <summary>Maintenance configured for this context's store.</summary>
    public abstract IOnceGuardMaintenance Maintenance { get; }

    /// <summary>Schema manager configured for this context's store.</summary>
    public abstract IOnceGuardSchemaManager Schema { get; }

    /// <summary>Leased execute-once API configured for this context's store.</summary>
    public abstract IOnceGuardLeases Leases { get; }

    /// <summary>Opens a new connection to the test database.</summary>
    public abstract Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>Test helper: sets <c>expires_at</c> of a key to the past using the database clock.</summary>
    public abstract Task ExpireKeyAsync(string scope, string value, CancellationToken cancellationToken = default);

    /// <summary>Test helper: sets <c>locked_until</c> of a lease to the past using the database clock.</summary>
    public abstract Task ExpireLeaseAsync(string scope, string value, CancellationToken cancellationToken = default);

    /// <summary>Test helper: takes a row lock on a key inside <paramref name="transaction"/>.</summary>
    public abstract Task LockKeyRowAsync(
        DbTransaction transaction,
        string scope,
        string value,
        CancellationToken cancellationToken = default);

    /// <summary>Test helper: creates the business-effects table used by the multi-worker test.</summary>
    public abstract Task EnsureBusinessTableAsync(CancellationToken cancellationToken = default);

    /// <summary>Test helper: inserts one business row keyed by <paramref name="keyIndex"/> on the caller's transaction.</summary>
    public abstract Task WriteBusinessRowAsync(
        DbTransaction transaction,
        int keyIndex,
        CancellationToken cancellationToken = default);

    /// <summary>Test helper: counts the rows of the business-effects table.</summary>
    public abstract Task<int> CountBusinessRowsAsync(CancellationToken cancellationToken = default);

    public abstract ValueTask DisposeAsync();
}
