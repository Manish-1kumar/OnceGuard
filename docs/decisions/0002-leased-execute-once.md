# ADR 0002: Leased execute-once mode (0.2)

- **Status:** Accepted. Implementation started on 2026-12-21.
- **Date:** 2026-12-21
- **Context documents:** [ADR 0001](0001-scope-api-and-storage.md); Leonix blueprint, section 15.12 (phase P4).

## Context

The claim mode in 0.1 makes database effects exactly-once. It cannot help when the side effect is outside the database,
for example a payment API call. There, the call can succeed and the process can crash before the key commits.

A lease fixes this pattern:

1. Acquire a lease for the key, and commit it. One caller owns the operation at a time.
2. Call the external system, with that system's own idempotency key.
3. Complete the lease in a new transaction and store the result, or release the lease after a retryable failure.

If the worker crashes between steps 1 and 3, the lease expires by the database clock. Another worker takes it over, gets
a new fencing token, and repeats the call. The external system's idempotency key makes the repeat safe. The old worker's
token is fenced: its completion is rejected.

## Decision

### 1. Public API

Add these types to `Leonix.OnceGuard`:

```csharp
public enum LeaseStatus { Acquired, InProgress, Completed, FingerprintMismatch }

/// LockToken is set for Acquired only. LockedUntil is set for Acquired and InProgress.
/// Result holds the stored bytes for Completed.
public readonly record struct LeaseResult(
    LeaseStatus Status,
    Guid LockToken,
    DateTimeOffset? LockedUntil,
    ReadOnlyMemory<byte> Result);

public sealed class LeaseOptions
{
    public TimeSpan? LeaseDuration { get; init; }            // default: OnceGuardOptions.DefaultLeaseDuration (30 s); 1 s to 1 h
    public TimeSpan? Retention { get; init; }                // default: OnceGuardOptions.DefaultRetention; 1 minute to 3650 days
    public ReadOnlyMemory<byte> Fingerprint { get; init; }   // empty: no check; at most 64 bytes
}

public interface IOnceGuardLeases
{
    ValueTask<LeaseResult> TryAcquireAsync(DbTransaction transaction, IdempotencyKey key, CancellationToken cancellationToken = default);
    ValueTask<LeaseResult> TryAcquireAsync(DbTransaction transaction, IdempotencyKey key, LeaseOptions options, CancellationToken cancellationToken = default);
    Task CompleteAsync(DbTransaction transaction, IdempotencyKey key, Guid lockToken, ReadOnlyMemory<byte> result, CancellationToken cancellationToken = default);
    Task ReleaseAsync(DbTransaction transaction, IdempotencyKey key, Guid lockToken, CancellationToken cancellationToken = default);
}
```

- Add `OnceGuardOptions.DefaultLeaseDuration` (default 30 seconds, range 1 second to 1 hour).
- Results are raw bytes, at most 65,536 bytes. The caller supplies the serializer. OnceGuard never stores or resolves CLR
  type names.
- The storage SPI gets a capability interface, `Leonix.OnceGuard.Storage.IOnceGuardLeaseStore`, following ADR 0001 and
  DbRelay ADR 0003. `IOnceGuardStore` does not change.
- The default lease service also adds event ID `1004` (Debug) and the counter `onceguard.leases` with tags `status` and
  `scope`. Key values and fingerprints are never logged.

### 2. Storage

One extra table per schema, `<table>_leases` (names are bounded and hashed when long):

| Column | PostgreSQL | SQL Server |
|---|---|---|
| `scope`, `key` | `text` | `nvarchar(100)`, `nvarchar(200)` with `COLLATE Latin1_General_100_BIN2` |
| `lock_token` | `uuid` | `uniqueidentifier` |
| `state` | `smallint` (0 = in progress, 1 = completed) | `smallint` |
| `fingerprint` | `bytea NULL` | `varbinary(64) NULL` |
| `result` | `bytea NULL` | `varbinary(65536) NULL` |
| `locked_until`, `started_at`, `completed_at`, `expires_at` | `timestamptz` (`completed_at` NULL) | `datetimeoffset(7)` (`completed_at` NULL) |

The primary key is `(scope, key)`; SQL Server uses `IGNORE_DUP_KEY = ON`. An index on `expires_at` is created inside a
catalog check.

**Acquire, in one statement (PostgreSQL) or one batch (SQL Server):**

- Insert a new row, or take over an existing row when `expires_at <= database now` or (`state = 0` and
  `locked_until <= database now`). The takeover resets the lock token, state, fingerprint and result.
- Otherwise read the existing row back (PostgreSQL uses `FOR SHARE`): state 1 gives `Completed` with the stored result;
  state 0 gives `InProgress` and `LockedUntil`.
- A fingerprint mismatch on an existing row gives `FingerprintMismatch`.

**Complete:** `UPDATE ... SET state = 1, result = @result, completed_at = now, expires_at = now + (expires_at -
started_at) WHERE key AND lock_token = @token AND state = 0 AND locked_until > now`. If no row is updated, throw
`InvalidOperationException`: the lease expired or another owner holds it. The fencing check is in the `WHERE` clause, so
the database decides, not the clock of the application.

**Release:** `DELETE ... WHERE key AND lock_token = @token AND state = 0`. If no row is deleted, throw
`InvalidOperationException`.

**Purge:** the existing bounded purge also removes expired lease rows, in the same `maxCount` budget.

### 3. Semantics and limits

| Case | Result |
|---|---|
| No row | New lease, `Acquired` with a new lock token |
| Live lease held by another caller | `InProgress` with `LockedUntil` (the other caller's token is never returned) |
| Completed row, same or no fingerprint | `Completed` with the stored result |
| Completed or live row with a different fingerprint | `FingerprintMismatch` |
| Expired lease (by database clock) | Taken over: `Acquired` with a new lock token; the old token is fenced |
| Old token completes or releases after takeover | `InvalidOperationException`; nothing changes |
| Worker crash after the acquire commit | The lease expires; another worker takes it over |
| Worker crash before the acquire commit | The lease row rolls back; the next worker acquires it |
| Result larger than 65,536 bytes | `ArgumentException` before any SQL runs |
| Empty lock token | `ArgumentException` |

The caller must commit the acquire transaction before it makes the external call, and use the external system's own
idempotency key. Leased mode alone gives at-most-one worker at a time, not exactly-once external effects.

### 4. Target framework and release

- `net10.0` only, as ADR 0001.
- Release `0.2.0` after 0.1.0, because it adds public API without breaking 0.1.
- Oracle and MySQL stores are added only when requested; they must implement `IOnceGuardLeaseStore` and pass the shared
  lease conformance suite.

## Consequences

- Users with side effects outside the database get a documented pattern and a tested primitive in the same package and
  schema.
- Each schema gets one more table. The cleanup service keeps both tables bounded.
- Replay of stored results requires callers to treat the bytes as untrusted input (the bytes are theirs, but the row
  lives in a shared table). The result is returned as raw bytes; OnceGuard does not deserialize it.

## Alternatives considered

| Alternative | Rejected because |
|---|---|
| Put both modes in one table | Claim rows have no state or result; a shared table adds NULL columns and a second meaning to every claim query |
| Return CLR objects from the database | Requires type names stored in the database; OnceGuard never resolves types from stored strings |
| Use the application clock for lease expiry | Clock skew between workers causes two owners; every comparison uses the database clock |
| Hold one long database transaction across the external call | The transaction stays open during network I/O, locks rows and breaks on crash (and violates the caller-owned transaction rule) |
