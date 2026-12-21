using Leonix.OnceGuard.Storage;

namespace Leonix.OnceGuard.Tests;

public sealed class LeaseValidationAndSemanticsTests
{
    [Fact]
    public async Task InvalidKey_ThrowsArgumentException()
    {
        var (service, _, _) = Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var ex = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.TryAcquireAsync(transaction, new IdempotencyKey("", "value")));
        Assert.Equal("key", ex.ParamName);
        await transaction.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3601)]
    [InlineData(7200)]
    public async Task LeaseDurationOutsideRange_Throws(int seconds)
    {
        var (service, _, _) = Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await service.TryAcquireAsync(
                transaction,
                new IdempotencyKey("scope", "value"),
                new LeaseOptions { LeaseDuration = TimeSpan.FromSeconds(seconds) }));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task InvalidRetentionAndFingerprint_AreRejected()
    {
        var (service, _, _) = Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();
        var key = new IdempotencyKey("scope", "value");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await service.TryAcquireAsync(transaction, key, new LeaseOptions { Retention = TimeSpan.FromSeconds(5) }));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.TryAcquireAsync(transaction, key, new LeaseOptions { Fingerprint = new byte[65] }));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task Defaults_ArePassedToStore()
    {
        var options = new OnceGuardOptions
        {
            DefaultLeaseDuration = TimeSpan.FromSeconds(45),
            DefaultRetention = TimeSpan.FromHours(2),
        };
        var (service, store, _) = Create(options);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await service.TryAcquireAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(TimeSpan.FromSeconds(45), store.LastLease!.Value.LeaseDuration);
        Assert.Equal(TimeSpan.FromHours(2), store.LastLease!.Value.Retention);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task Acquired_ReturnsOwnTokenAndExpiry()
    {
        var (service, store, _) = Create();
        var lockedUntil = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        store.Outcome = new StoreLeaseOutcome(true, false, null, lockedUntil, null);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await service.TryAcquireAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(LeaseStatus.Acquired, result.Status);
        Assert.NotEqual(Guid.Empty, result.LockToken);
        Assert.Equal(store.LastLease!.Value.LockToken, result.LockToken);
        Assert.Equal(lockedUntil, result.LockedUntil);
        Assert.True(result.Result.IsEmpty);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task InProgress_ReturnsNoToken()
    {
        var (service, store, _) = Create();
        var lockedUntil = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        store.Outcome = new StoreLeaseOutcome(false, false, null, lockedUntil, null);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await service.TryAcquireAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(LeaseStatus.InProgress, result.Status);
        Assert.Equal(Guid.Empty, result.LockToken);
        Assert.Equal(lockedUntil, result.LockedUntil);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task Completed_ReturnsStoredResult()
    {
        var (service, store, _) = Create();
        store.Outcome = new StoreLeaseOutcome(false, true, null, default, [1, 2, 3]);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await service.TryAcquireAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(LeaseStatus.Completed, result.Status);
        Assert.Equal(new byte[] { 1, 2, 3 }, result.Result.ToArray());
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task CompletedWithDifferentFingerprint_ReturnsMismatch()
    {
        var (service, store, _) = Create();
        store.Outcome = new StoreLeaseOutcome(false, true, [1, 3], default, [9]);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await service.TryAcquireAsync(
            transaction,
            new IdempotencyKey("scope", "value"),
            new LeaseOptions { Fingerprint = new byte[] { 1, 2 } });

        Assert.Equal(LeaseStatus.FingerprintMismatch, result.Status);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task Complete_RejectsOversizedResultAndEmptyToken()
    {
        var (service, _, _) = Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();
        var key = new IdempotencyKey("scope", "value");

        var tooBig = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CompleteAsync(transaction, key, Guid.NewGuid(), new byte[LeaseService.MaxResultBytes + 1]));
        Assert.Equal("result", tooBig.ParamName);

        var emptyToken = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CompleteAsync(transaction, key, Guid.Empty, ReadOnlyMemory<byte>.Empty));
        Assert.Equal("lockToken", emptyToken.ParamName);

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task LostLease_OnCompleteOrRelease_ThrowsInvalidOperationException()
    {
        var (service, store, _) = Create();
        store.CompleteResult = false;
        store.ReleaseResult = false;
        var (_, transaction) = await TestGuardFactory.OpenAsync();
        var key = new IdempotencyKey("scope", "value");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.CompleteAsync(transaction, key, Guid.NewGuid(), ReadOnlyMemory<byte>.Empty));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.ReleaseAsync(transaction, key, Guid.NewGuid()));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task T18_LeaseLog_DoesNotContainKeyValue()
    {
        var (service, _, logger) = Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await service.TryAcquireAsync(
            transaction,
            new IdempotencyKey("payments.charge", "secret-key-value-xyz"),
            new LeaseOptions { Fingerprint = new byte[] { 9, 9, 9, 9 } });

        var text = string.Join("\n", logger.Messages);
        Assert.Contains("payments.charge", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-key-value-xyz", text, StringComparison.Ordinal);
        await transaction.DisposeAsync();
    }

    private static (LeaseService Service, FakeLeaseStore Store, CapturingLogger<LeaseService> Logger) Create(
        OnceGuardOptions? options = null)
    {
        var store = new FakeLeaseStore();
        var logger = new CapturingLogger<LeaseService>();
        var service = new LeaseService(store, options ?? new OnceGuardOptions(), logger);
        return (service, store, logger);
    }
}
