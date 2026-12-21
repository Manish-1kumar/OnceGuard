using System.Data;
using System.Data.Common;

namespace Leonix.OnceGuard.Storage.Conformance;

/// <summary>
/// The leased execute-once contract that every provider runs unchanged (blueprint phase P4: lease expiry, fencing and
/// crash outcomes). Derived classes provide a fresh <see cref="OnceGuardTestContext"/> per test.
/// </summary>
public abstract class OnceGuardLeaseConformanceTests : IAsyncLifetime
{
    private OnceGuardTestContext _context = null!;

    protected OnceGuardTestContext Context => _context;

    protected abstract Task<OnceGuardTestContext> CreateContextAsync();

    public async ValueTask InitializeAsync()
    {
        _context = await CreateContextAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _context.DisposeAsync();
    }

    /// <summary>L1: acquire, another caller sees InProgress, complete, then the stored result is replayed.</summary>
    [Fact]
    public async Task L1_Acquire_Complete_ReplayResult()
    {
        var key = new IdempotencyKey("lease", "l1");
        byte[] result = [4, 5, 6];

        Guid token;
        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var acquired = await Context.Leases.TryAcquireAsync(transaction, key);
            Assert.Equal(LeaseStatus.Acquired, acquired.Status);
            Assert.NotEqual(Guid.Empty, acquired.LockToken);
            Assert.NotNull(acquired.LockedUntil);
            token = acquired.LockToken;
            await transaction.CommitAsync();
        }

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var inProgress = await Context.Leases.TryAcquireAsync(transaction, key);
            Assert.Equal(LeaseStatus.InProgress, inProgress.Status);
            Assert.Equal(Guid.Empty, inProgress.LockToken);
            Assert.NotNull(inProgress.LockedUntil);

            await Context.Leases.CompleteAsync(transaction, key, token, result);
            await transaction.CommitAsync();
        }

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var completed = await Context.Leases.TryAcquireAsync(transaction, key);
            Assert.Equal(LeaseStatus.Completed, completed.Status);
            Assert.Equal(Guid.Empty, completed.LockToken);
            Assert.Equal(result, completed.Result.ToArray());
            await transaction.RollbackAsync();
        }
    }

    /// <summary>L2: an expired lease is taken over; the old lock token is fenced out of completion.</summary>
    [Fact]
    public async Task L2_ExpiredLease_IsTakenOver_AndOldTokenIsFenced()
    {
        var key = new IdempotencyKey("lease", "l2");
        byte[] oldResult = [1];
        byte[] newResult = [2];

        var oldToken = await AcquireAndCommitAsync(key);
        await Context.ExpireLeaseAsync(key.Scope, key.Value);

        var newToken = await AcquireAndCommitAsync(key);
        Assert.NotEqual(oldToken, newToken);

        // The old holder can no longer complete: the fencing token changed.
        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await Context.Leases.CompleteAsync(transaction, key, oldToken, oldResult));
            await transaction.RollbackAsync();
        }

        await CompleteAndCommitAsync(key, newToken, newResult);

        var completed = await AcquireAsync(key);
        Assert.Equal(LeaseStatus.Completed, completed.Status);
        Assert.Equal(newResult, completed.Result.ToArray());
    }

    /// <summary>L3: release frees the lease; a stale token cannot complete or release.</summary>
    [Fact]
    public async Task L3_Release_FreesLease_AndStaleTokenIsRejected()
    {
        var key = new IdempotencyKey("lease", "l3");

        var firstToken = await AcquireAndCommitAsync(key);

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Context.Leases.ReleaseAsync(transaction, key, firstToken);
            await transaction.CommitAsync();
        }

        var secondToken = await AcquireAndCommitAsync(key);
        Assert.NotEqual(firstToken, secondToken);

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await Context.Leases.CompleteAsync(transaction, key, firstToken, ReadOnlyMemory<byte>.Empty));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await Context.Leases.ReleaseAsync(transaction, key, firstToken));
            await transaction.RollbackAsync();
        }

        // The current token still owns the lease.
        await Context.ExpireLeaseAsync(key.Scope, key.Value);
        Assert.NotEqual(Guid.Empty, await AcquireAndCommitAsync(key));
    }

    /// <summary>L4: a completed key with a different fingerprint reports FingerprintMismatch.</summary>
    [Fact]
    public async Task L4_FingerprintMismatch_OnCompletedKey()
    {
        var key = new IdempotencyKey("lease", "l4");
        byte[] fingerprint = [9, 9, 9];
        byte[] other = [9, 9, 8];

        Guid token;
        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var acquired = await Context.Leases.TryAcquireAsync(
                transaction,
                key,
                new LeaseOptions { Fingerprint = fingerprint });
            Assert.Equal(LeaseStatus.Acquired, acquired.Status);
            token = acquired.LockToken;
            await transaction.CommitAsync();
        }

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Context.Leases.CompleteAsync(transaction, key, token, new byte[] { 7 });
            await transaction.CommitAsync();
        }

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var mismatch = await Context.Leases.TryAcquireAsync(
                transaction,
                key,
                new LeaseOptions { Fingerprint = other });
            Assert.Equal(LeaseStatus.FingerprintMismatch, mismatch.Status);

            var replay = await Context.Leases.TryAcquireAsync(
                transaction,
                key,
                new LeaseOptions { Fingerprint = fingerprint });
            Assert.Equal(LeaseStatus.Completed, replay.Status);
            Assert.Equal(new byte[] { 7 }, replay.Result.ToArray());
            await transaction.RollbackAsync();
        }
    }

    private async Task<Guid> AcquireAndCommitAsync(IdempotencyKey key)
    {
        Guid token;
        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            var acquired = await Context.Leases.TryAcquireAsync(transaction, key);
            Assert.Equal(LeaseStatus.Acquired, acquired.Status);
            token = acquired.LockToken;
            await transaction.CommitAsync();
        }

        return token;
    }

    private async Task CompleteAndCommitAsync(IdempotencyKey key, Guid token, byte[] result)
    {
        await using var connection = await Context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await Context.Leases.CompleteAsync(transaction, key, token, result);
        await transaction.CommitAsync();
    }

    private async Task<LeaseResult> AcquireAsync(IdempotencyKey key)
    {
        await using var connection = await Context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result = await Context.Leases.TryAcquireAsync(transaction, key);
        await transaction.RollbackAsync();
        return result;
    }
}
