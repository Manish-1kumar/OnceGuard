using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard;

/// <summary>The default <see cref="IOnceGuard"/> implementation. Thread-safe and stateless.</summary>
internal sealed class GuardService : IOnceGuard, IOnceGuardMaintenance
{
    internal const int MaxScopeLength = 100;
    internal const int MaxValueLength = 200;
    internal const int MaxFingerprintBytes = 64;
    internal const int MaxPurgeCount = 100_000;

    private readonly IOnceGuardStore _store;
    private readonly OnceGuardOptions _options;
    private readonly ILogger _logger;

    public GuardService(IOnceGuardStore store, OnceGuardOptions options, ILogger<GuardService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _options = options;
        _logger = logger;
    }

    public ValueTask<ClaimResult> TryClaimAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        CancellationToken cancellationToken = default)
        => TryClaimAsync(transaction, key, new ClaimOptions(), cancellationToken);

    public ValueTask<ClaimResult> TryClaimAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        ClaimOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(options);
        ValidateKey(key);

        var retention = options.Retention ?? _options.DefaultRetention;
        OnceGuardOptions.ValidateRetention(retention, nameof(options));
        if (options.Fingerprint.Length > MaxFingerprintBytes)
        {
            throw new ArgumentException(
                $"The fingerprint can be at most {MaxFingerprintBytes} bytes.",
                nameof(options));
        }

        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The transaction has completed or was disposed.");
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The transaction's connection is not open.");
        }

        _store.ValidateCallerResources(connection, transaction);

        return TryClaimCoreAsync(connection, transaction, key, options.Fingerprint, retention, cancellationToken);
    }

    public async Task<int> PurgeExpiredAsync(int maxCount, CancellationToken cancellationToken = default)
    {
        if (maxCount < 1 || maxCount > MaxPurgeCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxCount),
                maxCount,
                $"maxCount must be between 1 and {MaxPurgeCount}.");
        }

        var deleted = await _store.PurgeExpiredAsync(maxCount, cancellationToken).ConfigureAwait(false);
        OnceGuardMetrics.Purged.Add(deleted);
        if (deleted > 0)
        {
            OnceGuardLog.Purged(_logger, deleted);
        }

        return deleted;
    }

    private async ValueTask<ClaimResult> TryClaimCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        IdempotencyKey key,
        ReadOnlyMemory<byte> fingerprint,
        TimeSpan retention,
        CancellationToken cancellationToken)
    {
        var claim = new StoreClaim(key.Scope, key.Value, Guid.NewGuid(), fingerprint, retention);
        var outcome = await _store.TryClaimAsync(connection, transaction, claim, cancellationToken).ConfigureAwait(false);

        ClaimResult result;
        if (outcome.Claimed)
        {
            result = new ClaimResult(ClaimStatus.Claimed, null);
        }
        else if (!fingerprint.IsEmpty
            && outcome.ExistingFingerprint is { Length: > 0 } existing
            && !existing.AsSpan().SequenceEqual(fingerprint.Span))
        {
            result = new ClaimResult(ClaimStatus.FingerprintMismatch, outcome.OriginallyClaimedAt);
        }
        else
        {
            result = new ClaimResult(ClaimStatus.Duplicate, outcome.OriginallyClaimedAt);
        }

        var status = result.Status.ToString();
        OnceGuardMetrics.Claims.Add(1, new KeyValuePair<string, object?>("status", status), new KeyValuePair<string, object?>("scope", key.Scope));
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var keyHash = HashValue(key.Value);
            OnceGuardLog.ClaimEvaluated(_logger, key.Scope, keyHash, status);
        }

        return result;
    }

    internal static void ValidateKey(IdempotencyKey key)
    {
        ValidatePart(key.Scope, MaxScopeLength, "scope", nameof(key));
        ValidatePart(key.Value, MaxValueLength, "value", nameof(key));
    }

    private static void ValidatePart(string? part, int maxLength, string partName, string paramName)
    {
        if (string.IsNullOrEmpty(part))
        {
            throw new ArgumentException($"The key {partName} must not be null or empty.", paramName);
        }

        if (part.Length > maxLength)
        {
            throw new ArgumentException($"The key {partName} can be at most {maxLength} characters.", paramName);
        }

        if (part.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException($"The key {partName} must not contain U+0000.", paramName);
        }
    }

    /// <summary>Returns the first 8 bytes of the SHA-256 hash of the key value, as lower-case hex. Safe to log.</summary>
    internal static string HashValue(string value)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), hash);
        return Convert.ToHexStringLower(hash[..8]);
    }
}
