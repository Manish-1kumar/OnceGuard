# Leased mode (side effects outside the database)

Use the leased execute-once mode when the effect is **not** a write to the same database, for example a payment API call
or an email. The claim mode cannot make those effects exactly-once, because the external system commits separately.

**When not to use it:** the effect is a write to the same database. Use the [claim mode](getting-started.md) instead; it
is stronger and simpler. If duplicates are harmless, use neither.

## How it works

1. **Acquire** the lease for a key and commit. One caller owns the operation at a time. The database clock measures the
   lease.
2. **Call** the external system with that system's own idempotency key.
3. **Complete** the lease in a new transaction and store the result, or **release** the lease after a retryable failure.

If the worker crashes between 1 and 3, the lease expires and another worker takes it over with a new lock token. The old
token is fenced: its completion is rejected. The external system's idempotency key makes the repeated call safe.

## Example

```csharp
using Leonix.OnceGuard;

var leases = app.Services.GetRequiredService<IOnceGuardLeases>();
var key = new IdempotencyKey("payments.charge", orderId.ToString("N"));

// 1. Acquire and commit BEFORE the external call.
Guid lockToken;
await using (var connection = await dataSource.OpenConnectionAsync(ct))
await using (var transaction = await connection.BeginTransactionAsync(ct))
{
    var lease = await leases.TryAcquireAsync(
        transaction,
        key,
        new LeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) },
        ct);

    switch (lease.Status)
    {
        case LeaseStatus.Acquired:
            lockToken = lease.LockToken;
            break;
        case LeaseStatus.InProgress:
            return; // another worker is calling the provider now
        case LeaseStatus.Completed:
            return; // use lease.Result if you store a result
        case LeaseStatus.FingerprintMismatch:
            throw new InvalidOperationException("The key was used for a different request.");
        default:
            throw new InvalidOperationException($"Unexpected lease status {lease.Status}.");
    }

    await transaction.CommitAsync(ct);
}

// 2. Make the external call. Pass the provider's own idempotency key.
var receipt = await payments.ChargeAsync(orderId, idempotencyKey: key.Value, ct);

// 3. Complete in a new transaction and store the serialized result (at most 65,536 bytes).
byte[] result = Serialize(receipt);
await using (var connection = await dataSource.OpenConnectionAsync(ct))
await using (var transaction = await connection.BeginTransactionAsync(ct))
{
    await leases.CompleteAsync(transaction, key, lockToken, result, ct);
    await transaction.CommitAsync(ct);
}
```

Release after a retryable failure so another worker can try at once:

```csharp
await leases.ReleaseAsync(transaction, key, lockToken, ct);
```

## Rules

- **Commit before the external call.** An uncommitted lease is not visible to other workers.
- **Use the external system's idempotency key.** Leased mode gives at-most-one worker at a time. It does not make the
  external system exactly-once by itself.
- **Keep `LeaseDuration` longer than the normal external call.** If the call takes longer, another worker can take over.
  A worker whose lease was taken over is rejected at completion.
- **Serialize results yourself.** OnceGuard stores and returns raw bytes. It never stores or resolves type names.
- **Never trust the result blindly.** Treat the bytes as input from your own table: deserialize with your serializer and
  validate the result.

## Storage and cleanup

The mode uses a second table, `<table>_leases`, in the same schema. `EnsureCreatedAsync()` creates both tables; it is
idempotent. The cleanup service and `PurgeExpiredAsync` remove expired rows from both tables within the same `maxCount`
budget.

## Tests

The lease contract runs in the shared conformance suite (`OnceGuardLeaseConformanceTests`: L1–L4) against every
provider: acquire/complete/replay, lease expiry and fencing, release and stale tokens, and fingerprint mismatch. The
[failures and limits](reliability.md) are listed with the claim guarantees.
