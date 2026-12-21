using System.Data;
using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard.Tests;

public sealed class KeyValidationTests
{
    [Theory]
    [InlineData("", "value")]
    [InlineData("scope", "")]
    [InlineData(null, "value")]
    [InlineData("scope", null)]
    [InlineData("has\0null", "value")]
    [InlineData("scope", "has\0null")]
    public async Task InvalidKey_ThrowsArgumentException(string? scope, string? value)
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey(scope!, value!)));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task TooLongParts_ThrowArgumentException()
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey(new string('s', 101), "value")));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", new string('v', 201))));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task BoundaryLengths_AreAccepted()
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey(new string('s', 100), new string('v', 200)));

        Assert.Equal(ClaimStatus.Claimed, result.Status);
        await transaction.DisposeAsync();
    }
}

public sealed class ClaimSemanticsTests
{
    [Fact]
    public async Task Claimed_ReturnsClaimedWithNoOriginalTime()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        store.Outcome = new StoreClaimOutcome(true, null, default);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(new ClaimResult(ClaimStatus.Claimed, null), result);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task ExistingWithSameFingerprint_ReturnsDuplicate()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        var claimedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        store.Outcome = new StoreClaimOutcome(false, [1, 2], claimedAt);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("scope", "value"),
            new ClaimOptions { Fingerprint = new byte[] { 1, 2 } });

        Assert.Equal(new ClaimResult(ClaimStatus.Duplicate, claimedAt), result);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task ExistingWithDifferentFingerprint_ReturnsFingerprintMismatch()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        var claimedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        store.Outcome = new StoreClaimOutcome(false, [1, 2], claimedAt);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("scope", "value"),
            new ClaimOptions { Fingerprint = new byte[] { 1, 3 } });

        Assert.Equal(new ClaimResult(ClaimStatus.FingerprintMismatch, claimedAt), result);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task ExistingWithoutFingerprint_ReturnsDuplicateWhenNewHasFingerprint()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        var claimedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        store.Outcome = new StoreClaimOutcome(false, null, claimedAt);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("scope", "value"),
            new ClaimOptions { Fingerprint = new byte[] { 1, 2 } });

        Assert.Equal(ClaimStatus.Duplicate, result.Status);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task ExistingWithFingerprint_ReturnsDuplicateWhenNewHasNone()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        var claimedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        store.Outcome = new StoreClaimOutcome(false, [1, 2], claimedAt);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        var result = await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(ClaimStatus.Duplicate, result.Status);
        await transaction.DisposeAsync();
    }
}

public sealed class RetentionAndFingerprintOptionTests
{
    [Fact]
    public async Task DefaultRetention_IsPassedToStore()
    {
        var options = new OnceGuardOptions { DefaultRetention = TimeSpan.FromHours(3) };
        var (guard, store, _) = TestGuardFactory.Create(options);
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value"));

        Assert.Equal(TimeSpan.FromHours(3), store.LastClaim!.Value.Retention);
        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task ExplicitRetention_OverridesDefault()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("scope", "value"),
            new ClaimOptions { Retention = TimeSpan.FromMinutes(5) });

        Assert.Equal(TimeSpan.FromMinutes(5), store.LastClaim!.Value.Retention);
        await transaction.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(-1)]
    public async Task RetentionOutsideRange_Throws(int seconds)
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        if (seconds < 0)
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value"), new ClaimOptions { Retention = TimeSpan.FromDays(4000) }));
        }
        else
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value"), new ClaimOptions { Retention = TimeSpan.FromSeconds(seconds) }));
        }

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task FingerprintLongerThan64Bytes_IsRejected()
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await guard.TryClaimAsync(
                transaction,
                new IdempotencyKey("scope", "value"),
                new ClaimOptions { Fingerprint = new byte[65] }));

        var accepted = await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("scope", "value"),
            new ClaimOptions { Fingerprint = new byte[64] });
        Assert.Equal(ClaimStatus.Claimed, accepted.Status);

        await transaction.DisposeAsync();
    }
}

public sealed class TransactionValidationTests
{
    [Fact]
    public async Task NullTransaction_ThrowsArgumentNullException()
    {
        var (guard, _, _) = TestGuardFactory.Create();

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await guard.TryClaimAsync(null!, new IdempotencyKey("scope", "value")));
    }

    [Fact]
    public async Task NullOptions_ThrowsArgumentNullException()
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value"), null!));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task CompletedTransaction_ThrowsInvalidOperationException()
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();
        await transaction.CommitAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value")));
    }

    [Fact]
    public async Task ClosedConnection_ThrowsInvalidOperationException()
    {
        var (guard, _, _) = TestGuardFactory.Create();
        var (connection, transaction) = await TestGuardFactory.OpenAsync();
        connection.SetState(ConnectionState.Closed);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value")));

        await transaction.DisposeAsync();
    }

    [Fact]
    public async Task UnsupportedConnection_PropagatesNotSupportedException()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        store.ValidationException = new NotSupportedException("wrong provider");
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await guard.TryClaimAsync(transaction, new IdempotencyKey("scope", "value")));

        await transaction.DisposeAsync();
    }
}

public sealed class PurgeTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100_001)]
    public async Task MaxCountOutsideRange_Throws(int maxCount)
    {
        var (guard, _, _) = TestGuardFactory.Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await guard.PurgeExpiredAsync(maxCount));
    }

    [Fact]
    public async Task Purge_ReturnsStoreCount()
    {
        var (guard, store, _) = TestGuardFactory.Create();
        store.PurgeResult = 7;

        Assert.Equal(7, await guard.PurgeExpiredAsync(10));
        Assert.Equal(1, store.PurgeCalls);
    }
}

public sealed class LoggingTests
{
    [Fact]
    public async Task T18_LogDoesNotContainKeyValueOrFingerprint()
    {
        var (guard, _, logger) = TestGuardFactory.Create();
        var (_, transaction) = await TestGuardFactory.OpenAsync();

        await guard.TryClaimAsync(
            transaction,
            new IdempotencyKey("billing.order-placed", "secret-key-value-xyz"),
            new ClaimOptions { Fingerprint = new byte[] { 9, 9, 9, 9 } });

        var text = string.Join("\n", logger.Messages);
        Assert.Contains("billing.order-placed", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-key-value-xyz", text, StringComparison.Ordinal);
        Assert.DoesNotContain("09-09-09-09", text, StringComparison.Ordinal);
        await transaction.DisposeAsync();
    }
}

public sealed class DependencyInjectionTests
{
    [Fact]
    public async Task AddOnceGuard_RegistersServices()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        var store = new FakeStore();
        services.AddOnceGuard(guard =>
        {
            guard.Services.AddSingleton<IOnceGuardStore>(store);
            guard.Options.DefaultRetention = TimeSpan.FromDays(2);
        });

        await using var provider = services.BuildServiceProvider();
        var guardService = provider.GetRequiredService<IOnceGuard>();
        Assert.Same(guardService, provider.GetRequiredService<IOnceGuardMaintenance>());
        Assert.Same(store, provider.GetRequiredService<IOnceGuardSchemaManager>());
        Assert.Equal(TimeSpan.FromDays(2), provider.GetRequiredService<OnceGuardOptions>().DefaultRetention);

        var connection = new FakeDbConnection();
        await using var transaction = await connection.BeginTransactionAsync();
        Assert.Equal(ClaimStatus.Claimed, (await guardService.TryClaimAsync(transaction, new IdempotencyKey("s", "v"))).Status);
    }

    [Fact]
    public void AddOnceGuard_WithoutStore_FailsOnResolve()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        services.AddOnceGuard(_ => { });

        using var provider = services.BuildServiceProvider();
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IOnceGuard>());
    }

    [Fact]
    public void AddOnceGuard_InvalidDefaultRetention_Throws()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddOnceGuard(guard => guard.Options.DefaultRetention = TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AddOnceGuardCleanup_BeforeAddOnceGuard_Throws()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();

        Assert.Throws<InvalidOperationException>(() => services.AddOnceGuardCleanup());
    }

    [Fact]
    public void AddOnceGuardCleanup_InvalidOptions_Throw()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddOnceGuard(_ => { });

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddOnceGuardCleanup(o => o.Interval = TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            services.AddOnceGuardCleanup(o => o.BatchSize = 0));
    }

    [Fact]
    public async Task CleanupService_RunsPurgeOnStart()
    {
        var store = new FakeStore { PurgeResult = 3 };
        var service = new OnceGuardCleanupService(
            new GuardService(store, new OnceGuardOptions(), new CapturingLogger<GuardService>()),
            new OnceGuardCleanupOptions { Interval = TimeSpan.FromHours(1), BatchSize = 50 },
            new CapturingLogger<OnceGuardCleanupService>());

        await service.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (store.PurgeCalls == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await service.StopAsync(CancellationToken.None);
        Assert.True(store.PurgeCalls >= 1, "The cleanup service must purge once it starts.");
    }
}
