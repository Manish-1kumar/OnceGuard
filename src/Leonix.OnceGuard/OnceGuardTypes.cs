namespace Leonix.OnceGuard;

/// <summary>
/// Identifies one unit of work. A key is unique within its scope.
/// </summary>
/// <remarks>
/// <para>
/// The scope must be 1 to 100 characters and the value must be 1 to 200 characters. Neither may contain the null character
/// (U+0000). Both are compared ordinally and case-sensitively on every database.
/// </para>
/// <para>
/// The guard validates the key on every call and throws <see cref="ArgumentException"/> for an invalid key.
/// </para>
/// </remarks>
/// <param name="Scope">The namespace of the key, for example a message type or an endpoint name.</param>
/// <param name="Value">The key value, for example a message identifier.</param>
public readonly record struct IdempotencyKey(string Scope, string Value);

/// <summary>The outcome of a claim attempt.</summary>
public enum ClaimStatus
{
    /// <summary>The key was claimed. The caller owns the work and must commit to keep the claim.</summary>
    Claimed,

    /// <summary>A live claim for the same key already exists. The caller should skip the work.</summary>
    Duplicate,

    /// <summary>A live claim exists and its stored fingerprint differs from the given fingerprint.</summary>
    FingerprintMismatch,
}

/// <summary>The result of <see cref="IOnceGuard.TryClaimAsync(System.Data.Common.DbTransaction, IdempotencyKey, CancellationToken)"/>.</summary>
/// <param name="Status">The claim outcome.</param>
/// <param name="OriginallyClaimedAt">
/// When the existing claim was made, by the database clock. <see langword="null"/> when <paramref name="Status"/> is
/// <see cref="ClaimStatus.Claimed"/>.
/// </param>
public readonly record struct ClaimResult(ClaimStatus Status, DateTimeOffset? OriginallyClaimedAt);

/// <summary>Per-call options for a claim.</summary>
public sealed class ClaimOptions
{
    /// <summary>
    /// How long the key is remembered after the claim commits. <see langword="null"/> uses
    /// <see cref="OnceGuardOptions.DefaultRetention"/>. Must be between 1 minute and 3650 days.
    /// </summary>
    public TimeSpan? Retention { get; init; }

    /// <summary>
    /// An optional fingerprint of the payload, for example a SHA-256 hash. Empty means no fingerprint check. At most 64
    /// bytes. Never logged.
    /// </summary>
    public ReadOnlyMemory<byte> Fingerprint { get; init; }
}
