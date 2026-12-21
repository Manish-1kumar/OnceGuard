using System.Data.Common;

namespace Leonix.OnceGuard.Storage;

/// <summary>A claim request passed to <see cref="IOnceGuardStore.TryClaimAsync"/>.</summary>
/// <param name="Scope">The validated key scope.</param>
/// <param name="Value">The validated key value.</param>
/// <param name="ClaimToken">A random token that identifies this claim attempt.</param>
/// <param name="Fingerprint">The validated fingerprint, or empty.</param>
/// <param name="Retention">The validated retention period.</param>
public readonly record struct StoreClaim(
    string Scope,
    string Value,
    Guid ClaimToken,
    ReadOnlyMemory<byte> Fingerprint,
    TimeSpan Retention);

/// <summary>The storage-level claim outcome.</summary>
/// <param name="Claimed"><see langword="true"/> when this attempt now owns the key.</param>
/// <param name="ExistingFingerprint">The stored fingerprint of a live claim, or <see langword="null"/> when none was stored.</param>
/// <param name="OriginallyClaimedAt">When the live claim was made, by the database clock. Meaningful only when <paramref name="Claimed"/> is <see langword="false"/>.</param>
public readonly record struct StoreClaimOutcome(
    bool Claimed,
    byte[]? ExistingFingerprint,
    DateTimeOffset OriginallyClaimedAt);

/// <summary>The storage SPI. Implement this interface to add a database provider.</summary>
/// <remarks>
/// Implementations are thread-safe. Every method uses the database clock for time comparisons and compares keys by
/// binary collation. A duplicate must never raise an error inside the caller's transaction.
/// </remarks>
public interface IOnceGuardStore
{
    /// <summary>
    /// Checks that the transaction and its connection are of the provider's type and belong together.
    /// </summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <exception cref="NotSupportedException">The connection or transaction is wrapped, profiled or of another provider.</exception>
    void ValidateCallerResources(DbConnection connection, DbTransaction transaction);

    /// <summary>
    /// Claims the key on the caller's connection and transaction: inserts a new record, or takes over an expired one.
    /// When a live record exists, returns it so the caller can compare fingerprints.
    /// </summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's transaction.</param>
    /// <param name="claim">The claim request.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The storage outcome.</returns>
    ValueTask<StoreClaimOutcome> TryClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        StoreClaim claim,
        CancellationToken cancellationToken);

    /// <summary>Deletes up to <paramref name="maxCount"/> expired keys on a new connection, skipping locked rows.</summary>
    /// <param name="maxCount">The maximum number of rows to delete.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The number of rows deleted.</returns>
    Task<int> PurgeExpiredAsync(int maxCount, CancellationToken cancellationToken);
}
