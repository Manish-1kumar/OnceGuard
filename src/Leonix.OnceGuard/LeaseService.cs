using System.Data;
using System.Data.Common;
using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard;

/// <summary>The default <see cref="IOnceGuardLeases"/> implementation. Thread-safe and stateless.</summary>
internal sealed class LeaseService : IOnceGuardLeases
{
    internal const int MaxResultBytes = 64 * 1024;

    private readonly IOnceGuardLeaseStore _store;
    private readonly OnceGuardOptions _options;
    private readonly ILogger _logger;

    public LeaseService(IOnceGuardLeaseStore store, OnceGuardOptions options, ILogger<LeaseService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _options = options;
        _logger = logger;
    }

    public ValueTask<LeaseResult> TryAcquireAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        CancellationToken cancellationToken = default)
        => TryAcquireAsync(transaction, key, new LeaseOptions(), cancellationToken);

    public ValueTask<LeaseResult> TryAcquireAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        LeaseOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(options);
        GuardService.ValidateKey(key);

        var leaseDuration = options.LeaseDuration ?? _options.DefaultLeaseDuration;
        OnceGuardOptions.ValidateLeaseDuration(leaseDuration, nameof(options));
        var retention = options.Retention ?? _options.DefaultRetention;
        OnceGuardOptions.ValidateRetention(retention, nameof(options));
        if (options.Fingerprint.Length > GuardService.MaxFingerprintBytes)
        {
            throw new ArgumentException(
                $"The fingerprint can be at most {GuardService.MaxFingerprintBytes} bytes.",
                nameof(options));
        }

        var connection = GetOpenConnection(transaction);
        _store.ValidateCallerResources(connection, transaction);

        return AcquireCoreAsync(connection, transaction, key, options.Fingerprint, leaseDuration, retention, cancellationToken);
    }

    public async Task CompleteAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        Guid lockToken,
        ReadOnlyMemory<byte> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        GuardService.ValidateKey(key);
        ValidateLockToken(lockToken);
        if (result.Length > MaxResultBytes)
        {
            throw new ArgumentException(
                $"The result can be at most {MaxResultBytes} bytes.",
                nameof(result));
        }

        var connection = GetOpenConnection(transaction);
        _store.ValidateCallerResources(connection, transaction);

        var updated = await _store.CompleteLeaseAsync(
            connection,
            transaction,
            key.Scope,
            key.Value,
            lockToken,
            result,
            cancellationToken).ConfigureAwait(false);
        if (!updated)
        {
            throw new InvalidOperationException("The lease expired or is held by another owner; the result was not stored.");
        }

        LogLease(key, "Completed");
    }

    public async Task ReleaseAsync(
        DbTransaction transaction,
        IdempotencyKey key,
        Guid lockToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        GuardService.ValidateKey(key);
        ValidateLockToken(lockToken);

        var connection = GetOpenConnection(transaction);
        _store.ValidateCallerResources(connection, transaction);

        var released = await _store.ReleaseLeaseAsync(
            connection,
            transaction,
            key.Scope,
            key.Value,
            lockToken,
            cancellationToken).ConfigureAwait(false);
        if (!released)
        {
            throw new InvalidOperationException("The lease expired or is held by another owner; nothing was released.");
        }

        LogLease(key, "Released");
    }

    private async ValueTask<LeaseResult> AcquireCoreAsync(
        DbConnection connection,
        DbTransaction transaction,
        IdempotencyKey key,
        ReadOnlyMemory<byte> fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        CancellationToken cancellationToken)
    {
        var request = new StoreLease(key.Scope, key.Value, Guid.NewGuid(), fingerprint, leaseDuration, retention);
        var outcome = await _store.TryAcquireLeaseAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false);

        LeaseResult result;
        if (outcome.Acquired)
        {
            result = new LeaseResult(LeaseStatus.Acquired, request.LockToken, outcome.LockedUntil, ReadOnlyMemory<byte>.Empty);
        }
        else if (!fingerprint.IsEmpty
            && outcome.ExistingFingerprint is { Length: > 0 } existing
            && !existing.AsSpan().SequenceEqual(fingerprint.Span))
        {
            result = new LeaseResult(LeaseStatus.FingerprintMismatch, Guid.Empty, outcome.LockedUntil, ReadOnlyMemory<byte>.Empty);
        }
        else if (outcome.Completed)
        {
            result = new LeaseResult(
                LeaseStatus.Completed,
                Guid.Empty,
                null,
                outcome.Result ?? ReadOnlyMemory<byte>.Empty);
        }
        else
        {
            result = new LeaseResult(LeaseStatus.InProgress, Guid.Empty, outcome.LockedUntil, ReadOnlyMemory<byte>.Empty);
        }

        LogLease(key, result.Status.ToString());
        return result;
    }

    private static DbConnection GetOpenConnection(DbTransaction transaction)
    {
        var connection = transaction.Connection
            ?? throw new InvalidOperationException("The transaction has completed or was disposed.");
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The transaction's connection is not open.");
        }

        return connection;
    }

    private static void ValidateLockToken(Guid lockToken)
    {
        if (lockToken == Guid.Empty)
        {
            throw new ArgumentException("The lock token must not be empty.", nameof(lockToken));
        }
    }

    private void LogLease(IdempotencyKey key, string status)
    {
        OnceGuardMetrics.Leases.Add(
            1,
            new KeyValuePair<string, object?>("status", status),
            new KeyValuePair<string, object?>("scope", key.Scope));
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            var keyHash = GuardService.HashValue(key.Value);
            OnceGuardLog.LeaseEvaluated(_logger, key.Scope, keyHash, status);
        }
    }
}
