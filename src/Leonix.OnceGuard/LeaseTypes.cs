using System.Data.Common;

namespace Leonix.OnceGuard;

/// <summary>The outcome of a lease acquisition.</summary>
public enum LeaseStatus
{
    /// <summary>This caller owns the lease and must run the operation.</summary>
    Acquired,

    /// <summary>Another caller holds a live lease. The operation is in progress; check again after the lease expires.</summary>
    InProgress,

    /// <summary>The operation completed. <see cref="LeaseResult.Result"/> holds the stored result, if any.</summary>
    Completed,

    /// <summary>The key has a different stored fingerprint. Do not use this result.</summary>
    FingerprintMismatch,
}

/// <summary>The result of <see cref="IOnceGuardLeases.TryAcquireAsync(DbTransaction, IdempotencyKey, CancellationToken)"/>.</summary>
/// <param name="Status">The lease outcome.</param>
/// <param name="LockToken">
/// The fencing token for <see cref="LeaseStatus.Acquired"/>; pass it to <see cref="IOnceGuardLeases.CompleteAsync"/> or
/// <see cref="IOnceGuardLeases.ReleaseAsync"/>. It is <see cref="Guid.Empty"/> in every other case.
/// </param>
/// <param name="LockedUntil">
/// When the current lease expires, by the database clock. Set for <see cref="LeaseStatus.Acquired"/> and
/// <see cref="LeaseStatus.InProgress"/>.
/// </param>
/// <param name="Result">The stored result bytes for <see cref="LeaseStatus.Completed"/>; empty otherwise.</param>
public readonly record struct LeaseResult(
    LeaseStatus Status,
    Guid LockToken,
    DateTimeOffset? LockedUntil,
    ReadOnlyMemory<byte> Result);

/// <summary>Per-call options for a leased operation.</summary>
public sealed class LeaseOptions
{
    /// <summary>
    /// How long this caller owns the lease before another caller may take it over. <see langword="null"/> uses
    /// <see cref="OnceGuardOptions.DefaultLeaseDuration"/>. Must be between 1 second and 1 hour.
    /// </summary>
    public TimeSpan? LeaseDuration { get; init; }

    /// <summary>
    /// How long a completed result is kept. <see langword="null"/> uses <see cref="OnceGuardOptions.DefaultRetention"/>.
    /// Must be between 1 minute and 3650 days.
    /// </summary>
    public TimeSpan? Retention { get; init; }

    /// <summary>
    /// An optional fingerprint of the request, for example a SHA-256 hash. Empty means no fingerprint check. At most 64
    /// bytes. Never logged.
    /// </summary>
    public ReadOnlyMemory<byte> Fingerprint { get; init; }
}

/// <summary>
/// Leased execute-once mode for side effects outside the database. One caller runs the operation at a time, the lease is
/// fenced by a lock token and measured by the database clock, and the completed result can be replayed.
/// </summary>
/// <remarks>
/// Use it for a payment API call or another external effect, together with that system's own idempotency key. Acquire
/// the lease and commit its transaction before the external call. Complete it in a new transaction after the call.
/// Implementations are thread-safe and never commit, roll back, dispose or change the settings of the caller's
/// transaction or session.
/// </remarks>
public interface IOnceGuardLeases
{
    /// <summary>Acquires the lease for <paramref name="key"/> with the default options.</summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The key to acquire.</param>
    /// <param name="cancellationToken">Cancels the database command.</param>
    /// <returns>The lease outcome.</returns>
    ValueTask<LeaseResult> TryAcquireAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        CancellationToken cancellationToken = default);

    /// <summary>Takes over, acquires or reads the lease for <paramref name="key"/>.</summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The key to acquire.</param>
    /// <param name="options">Per-call lease duration, retention and fingerprint.</param>
    /// <param name="cancellationToken">Cancels the database command.</param>
    /// <returns>The lease outcome.</returns>
    ValueTask<LeaseResult> TryAcquireAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        LeaseOptions options,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the operation as completed and stores its result. The result can be replayed by later callers.
    /// </summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The key of the operation.</param>
    /// <param name="lockToken">The fencing token returned by the acquisition.</param>
    /// <param name="result">The serialized result. At most 65,536 bytes. Empty means no result.</param>
    /// <param name="cancellationToken">Cancels the database command.</param>
    /// <exception cref="InvalidOperationException">The lease expired or another caller now owns it; nothing was stored.</exception>
    Task CompleteAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        Guid lockToken,
        ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the lease without a result, so another attempt can run at once (for example after a transient failure).
    /// </summary>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="key">The key of the operation.</param>
    /// <param name="lockToken">The fencing token returned by the acquisition.</param>
    /// <param name="cancellationToken">Cancels the database command.</param>
    /// <exception cref="InvalidOperationException">The lease expired or another caller now owns it; nothing was released.</exception>
    Task ReleaseAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        Guid lockToken,
        CancellationToken cancellationToken = default);
}
