using System.Data.Common;

namespace Leonix.OnceGuard.Storage;

/// <summary>An acquire request passed to <see cref="IOnceGuardLeaseStore.TryAcquireLeaseAsync"/>.</summary>
/// <param name="Scope">The validated key scope.</param>
/// <param name="Value">The validated key value.</param>
/// <param name="LockToken">A random token that identifies this lease holder.</param>
/// <param name="Fingerprint">The validated fingerprint, or empty.</param>
/// <param name="LeaseDuration">The validated lease duration.</param>
/// <param name="Retention">The validated retention period for the completed result.</param>
public readonly record struct StoreLease(
    string Scope,
    string Value,
    Guid LockToken,
    ReadOnlyMemory<byte> Fingerprint,
    TimeSpan LeaseDuration,
    TimeSpan Retention);

/// <summary>The storage-level lease outcome.</summary>
/// <param name="Acquired"><see langword="true"/> when this attempt now owns the lease.</param>
/// <param name="Completed"><see langword="true"/> when an existing record is completed; meaningful only when <paramref name="Acquired"/> is <see langword="false"/>.</param>
/// <param name="ExistingFingerprint">The stored fingerprint of the existing record, or <see langword="null"/>.</param>
/// <param name="LockedUntil">When the lease expires, by the database clock. Set when this attempt owns the lease or another caller holds it.</param>
/// <param name="Result">The stored result bytes of a completed record, or <see langword="null"/>.</param>
public readonly record struct StoreLeaseOutcome(
    bool Acquired,
    bool Completed,
    byte[]? ExistingFingerprint,
    DateTimeOffset LockedUntil,
    byte[]? Result);

/// <summary>
/// Optional storage capability for leased execute-once mode. A provider that supports it implements this interface on its
/// store and registers it as <see cref="IOnceGuardLeaseStore"/>.
/// </summary>
/// <remarks>
/// Implementations are thread-safe, use the database clock for every time comparison, and fence every state change by
/// the lock token.
/// </remarks>
public interface IOnceGuardLeaseStore
{
    /// <summary>
    /// Checks that the transaction and its connection are of the provider's type and belong together.
    /// </summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="NotSupportedException">The connection or transaction is wrapped, profiled or of another provider.</exception>
    void ValidateCallerResources(DbConnection connection, DbTransaction transaction);

    /// <summary>
    /// Inserts a new lease, takes over an expired lease, or reads the existing live or completed record.
    /// </summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="lease">The lease request.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The storage outcome.</returns>
    ValueTask<StoreLeaseOutcome> TryAcquireLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreLease lease,
        CancellationToken cancellationToken);

    /// <summary>Marks the lease completed and stores the result, only when <paramref name="lockToken"/> still owns a live lease.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scope">The validated key scope.</param>
    /// <param name="value">The validated key value.</param>
    /// <param name="lockToken">The fencing token.</param>
    /// <param name="result">The validated result bytes, or empty.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns><see langword="true"/> when the row was updated; <see langword="false"/> when the lease was lost or expired.</returns>
    ValueTask<bool> CompleteLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        string value,
        Guid lockToken,
        ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken);

    /// <summary>Deletes a live lease owned by <paramref name="lockToken"/>.</summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="scope">The validated key scope.</param>
    /// <param name="value">The validated key value.</param>
    /// <param name="lockToken">The fencing token.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns><see langword="true"/> when the row was deleted; <see langword="false"/> when the lease was lost or expired.</returns>
    ValueTask<bool> ReleaseLeaseAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        string value,
        Guid lockToken,
        CancellationToken cancellationToken);
}
