using System.Data.Common;

namespace Leonix.OnceGuard;

/// <summary>
/// Claims idempotency keys inside the caller's own database transaction.
/// </summary>
/// <remarks>
/// Implementations are thread-safe. They never commit, roll back, dispose or change the settings of the caller's
/// transaction or session. Call <see cref="TryClaimAsync(DbTransaction, IdempotencyKey, CancellationToken)"/> as the
/// first statement of the unit of work.
/// </remarks>
public interface IOnceGuard
{
    /// <summary>Claims <paramref name="key"/> with the default options.</summary>
    /// <param name="transaction">The caller's open transaction. It must not be null or completed.</param>
    /// <param name="key">The key to claim.</param>
    /// <param name="cancellationToken">Cancels the database command.</param>
    /// <returns>The claim outcome.</returns>
    /// <exception cref="ArgumentException">The key is invalid.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The transaction is completed or its connection is closed.</exception>
    /// <exception cref="NotSupportedException">The connection or transaction is not the configured provider's type.</exception>
    ValueTask<ClaimResult> TryClaimAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        CancellationToken cancellationToken = default);

    /// <summary>Claims <paramref name="key"/> with explicit options.</summary>
    /// <param name="transaction">The caller's open transaction. It must not be null or completed.</param>
    /// <param name="key">The key to claim.</param>
    /// <param name="options">Per-call retention and fingerprint.</param>
    /// <param name="cancellationToken">Cancels the database command.</param>
    /// <returns>The claim outcome.</returns>
    /// <exception cref="ArgumentException">The key or the options are invalid.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The transaction is completed or its connection is closed.</exception>
    /// <exception cref="NotSupportedException">The connection or transaction is not the configured provider's type.</exception>
    ValueTask<ClaimResult> TryClaimAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        ClaimOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>Maintenance operations on the key store, independent of a caller's transaction.</summary>
public interface IOnceGuardMaintenance
{
    /// <summary>
    /// Deletes up to <paramref name="maxCount"/> expired keys (expires_at at or before the database clock), skipping
    /// rows locked by other transactions. Never blocks claims.
    /// </summary>
    /// <param name="maxCount">The maximum number of rows to delete. Values from 1 to 100,000 are allowed.</param>
    /// <param name="cancellationToken">Cancels the purge command.</param>
    /// <returns>The number of rows deleted.</returns>
    Task<int> PurgeExpiredAsync(int maxCount, CancellationToken cancellationToken = default);
}

/// <summary>Explicit schema management for the key store.</summary>
public interface IOnceGuardSchemaManager
{
    /// <summary>
    /// Creates the schema, table and index if they do not exist. Idempotent: it never drops or rewrites data.
    /// </summary>
    /// <param name="cancellationToken">Cancels the schema command.</param>
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the idempotent creation script for the configured store.</summary>
    /// <returns>A SQL script that creates the schema, table and index if they do not exist.</returns>
    string GetCreateScript();
}
