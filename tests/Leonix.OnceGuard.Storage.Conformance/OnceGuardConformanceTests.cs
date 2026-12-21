using System.Data;
using System.Data.Common;

namespace Leonix.OnceGuard.Storage.Conformance;

/// <summary>
/// The storage contract that every provider runs unchanged (blueprint tests T1-T16 minus provider-specific cases).
/// Derived classes provide a fresh <see cref="OnceGuardTestContext"/> per test.
/// </summary>
public abstract class OnceGuardConformanceTests : IAsyncLifetime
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

    /// <summary>T1: claim and commit, then a new transaction gets Duplicate.</summary>
    [Fact]
    public async Task T1_ClaimCommitThenDuplicate()
    {
        var key = new IdempotencyKey("t1", "key-1");

        var first = await ClaimAndCommitAsync(key);
        Assert.Equal(ClaimStatus.Claimed, first.Status);
        Assert.Null(first.OriginallyClaimedAt);

        var second = await ClaimAndRollbackAsync(key);
        Assert.Equal(ClaimStatus.Duplicate, second.Status);
        Assert.NotNull(second.OriginallyClaimedAt);
    }

    /// <summary>T2: claim and roll back, then the next claim gets Claimed.</summary>
    [Fact]
    public async Task T2_ClaimRollbackThenClaimed()
    {
        var key = new IdempotencyKey("t2", "key-1");

        var first = await ClaimAndRollbackAsync(key);
        Assert.Equal(ClaimStatus.Claimed, first.Status);

        var second = await ClaimAndCommitAsync(key);
        Assert.Equal(ClaimStatus.Claimed, second.Status);
    }

    /// <summary>T3: concurrent claims, first commits; the second waits, then gets Duplicate.</summary>
    [Fact]
    public async Task T3_ConcurrentClaims_FirstCommits_SecondGetsDuplicate()
    {
        var key = new IdempotencyKey("t3", "key-1");

        await using var connection1 = await Context.OpenConnectionAsync();
        await using var connection2 = await Context.OpenConnectionAsync();
        await using var transaction1 = await connection1.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var transaction2 = await connection2.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var first = await Context.Guard.TryClaimAsync(transaction1, key);
        Assert.Equal(ClaimStatus.Claimed, first.Status);

        var secondTask = Context.Guard.TryClaimAsync(transaction2, key).AsTask();
        await Task.Delay(400);
        Assert.False(secondTask.IsCompleted, "The second claim must wait for the first transaction to end.");

        await transaction1.CommitAsync();

        var second = await secondTask;
        Assert.Equal(ClaimStatus.Duplicate, second.Status);
        await transaction2.RollbackAsync();
    }

    /// <summary>T4: concurrent claims, first rolls back; the second gets Claimed.</summary>
    [Fact]
    public async Task T4_ConcurrentClaims_FirstRollsBack_SecondGetsClaimed()
    {
        var key = new IdempotencyKey("t4", "key-1");

        await using var connection1 = await Context.OpenConnectionAsync();
        await using var connection2 = await Context.OpenConnectionAsync();
        await using var transaction1 = await connection1.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var transaction2 = await connection2.BeginTransactionAsync(IsolationLevel.ReadCommitted);

        var first = await Context.Guard.TryClaimAsync(transaction1, key);
        Assert.Equal(ClaimStatus.Claimed, first.Status);

        var secondTask = Context.Guard.TryClaimAsync(transaction2, key).AsTask();
        await Task.Delay(400);
        Assert.False(secondTask.IsCompleted, "The second claim must wait for the first transaction to end.");

        await transaction1.RollbackAsync();

        var second = await secondTask;
        Assert.Equal(ClaimStatus.Claimed, second.Status);
        await transaction2.CommitAsync();
    }

    /// <summary>T5: 16 workers x 1,000 keys x 3 deliveries: every business row exists exactly once.</summary>
    [Fact]
    public async Task T5_ManyWorkers_EveryBusinessRowExistsExactlyOnce()
    {
        const int workers = 16;
        const int keys = 1000;
        const int deliveries = 3;

        await Context.EnsureBusinessTableAsync();

        var tasks = Enumerable.Range(0, workers).Select(worker => Task.Run(async () =>
        {
            for (var delivery = 0; delivery < deliveries; delivery++)
            {
                for (var keyIndex = 0; keyIndex < keys; keyIndex++)
                {
                    var key = new IdempotencyKey("t5", $"key-{keyIndex}");
                    await using var connection = await Context.OpenConnectionAsync();
                    await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

                    var claim = await Context.Guard.TryClaimAsync(transaction, key);
                    if (claim.Status == ClaimStatus.Claimed)
                    {
                        await Context.WriteBusinessRowAsync(transaction, keyIndex);
                    }

                    await transaction.CommitAsync();
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(keys, await Context.CountBusinessRowsAsync());
    }

    /// <summary>T6: keys are compared ordinally and case-sensitively on every provider.</summary>
    [Fact]
    public async Task T6_KeysAreCaseSensitive()
    {
        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(new IdempotencyKey("t6", "Abc"))).Status);
        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(new IdempotencyKey("t6", "abc"))).Status);
        Assert.Equal(ClaimStatus.Duplicate, (await ClaimAndCommitAsync(new IdempotencyKey("t6", "Abc"))).Status);

        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(new IdempotencyKey("T6", "key"))).Status);
        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(new IdempotencyKey("t6", "key"))).Status);
    }

    /// <summary>T9: fingerprint rules.</summary>
    [Fact]
    public async Task T9_FingerprintRules()
    {
        var key = new IdempotencyKey("t9", "key-1");
        byte[] fingerprint = [1, 2, 3, 4];
        byte[] other = [1, 2, 3, 5];

        var first = await ClaimAndCommitAsync(key, fingerprint);
        Assert.Equal(ClaimStatus.Claimed, first.Status);

        Assert.Equal(ClaimStatus.Duplicate, (await ClaimAndCommitAsync(key, fingerprint)).Status);
        Assert.Equal(ClaimStatus.FingerprintMismatch, (await ClaimAndCommitAsync(key, other)).Status);
        Assert.Equal(ClaimStatus.Duplicate, (await ClaimAndCommitAsync(key)).Status);

        var noFingerprintKey = new IdempotencyKey("t9", "key-2");
        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(noFingerprintKey)).Status);
        Assert.Equal(ClaimStatus.Duplicate, (await ClaimAndCommitAsync(noFingerprintKey, fingerprint)).Status);
    }

    /// <summary>T10: after expires_at (database clock) the key can be claimed again; before it, Duplicate.</summary>
    [Fact]
    public async Task T10_ExpiredKeyCanBeClaimedAgain()
    {
        var key = new IdempotencyKey("t10", "key-1");

        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(key)).Status);
        Assert.Equal(ClaimStatus.Duplicate, (await ClaimAndCommitAsync(key)).Status);

        await Context.ExpireKeyAsync(key.Scope, key.Value);

        var reclaimed = await ClaimAndCommitAsync(key);
        Assert.Equal(ClaimStatus.Claimed, reclaimed.Status);
    }

    /// <summary>T11: purge deletes only expired keys, respects maxCount and skips locked rows.</summary>
    [Fact]
    public async Task T11_PurgeDeletesOnlyUnlockedExpiredKeysAndRespectsMaxCount()
    {
        string[] names = ["a", "b", "c", "d", "e", "f"];
        foreach (var name in names)
        {
            Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(new IdempotencyKey("t11", name))).Status);
        }

        foreach (var name in new[] { "a", "b", "c", "d", "e" })
        {
            await Context.ExpireKeyAsync("t11", name);
        }

        await using (var connection = await Context.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted))
        {
            await Context.LockKeyRowAsync(transaction, "t11", "a");

            // "a" is locked and skipped; maxCount bounds the delete to two rows.
            var deleted = await Context.Maintenance.PurgeExpiredAsync(2);
            Assert.Equal(2, deleted);

            await transaction.RollbackAsync();
        }

        // The remaining expired rows are "a" and the one not deleted by the bounded batch.
        var remaining = await Context.Maintenance.PurgeExpiredAsync(100);
        Assert.Equal(2, remaining);
        Assert.Equal(0, await Context.Maintenance.PurgeExpiredAsync(100));

        // The live key is untouched.
        Assert.Equal(ClaimStatus.Duplicate, (await ClaimAndCommitAsync(new IdempotencyKey("t11", "f"))).Status);
    }

    /// <summary>T12 (part): EnsureCreatedAsync is idempotent and GetCreateScript returns a script.</summary>
    [Fact]
    public async Task T12_SchemaCreationIsIdempotent()
    {
        await Context.Schema.EnsureCreatedAsync();
        await Context.Schema.EnsureCreatedAsync();

        Assert.False(string.IsNullOrWhiteSpace(Context.Schema.GetCreateScript()));
        Assert.Equal(ClaimStatus.Claimed, (await ClaimAndCommitAsync(new IdempotencyKey("t12", "key-1"))).Status);
    }

    /// <summary>T13: a completed transaction is rejected.</summary>
    [Fact]
    public async Task T13_CompletedTransactionIsRejected()
    {
        await using var connection = await Context.OpenConnectionAsync();
        var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await transaction.CommitAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Context.Guard.TryClaimAsync(transaction, new IdempotencyKey("t13", "key-1")));

        await transaction.DisposeAsync();
    }

    /// <summary>T14: a pre-cancelled token cancels the claim and leaves the transaction usable.</summary>
    [Fact]
    public async Task T14_CancellationBeforeCommand()
    {
        await using var connection = await Context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        var key = new IdempotencyKey("t14", "key-1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Context.Guard.TryClaimAsync(transaction, key, source.Token));

        // The caller's transaction is still open and usable by the caller.
        Assert.Equal(ClaimStatus.Claimed, (await Context.Guard.TryClaimAsync(transaction, key)).Status);
        await transaction.CommitAsync();
    }

    private async Task<ClaimResult> ClaimAndCommitAsync(IdempotencyKey key, byte[]? fingerprint = null)
    {
        await using var connection = await Context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result = await ClaimAsync(transaction, key, fingerprint);
        await transaction.CommitAsync();
        return result;
    }

    private async Task<ClaimResult> ClaimAndRollbackAsync(IdempotencyKey key, byte[]? fingerprint = null)
    {
        await using var connection = await Context.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var result = await ClaimAsync(transaction, key, fingerprint);
        await transaction.RollbackAsync();
        return result;
    }

    private ValueTask<ClaimResult> ClaimAsync(DbTransaction transaction, IdempotencyKey key, byte[]? fingerprint)
    {
        return fingerprint is null
            ? Context.Guard.TryClaimAsync(transaction, key)
            : Context.Guard.TryClaimAsync(transaction, key, new ClaimOptions { Fingerprint = fingerprint });
    }
}
