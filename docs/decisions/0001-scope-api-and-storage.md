# ADR 0001: OnceGuard 0.1 scope, public API and storage contract

- **Status:** Proposed. Waiting for the owner's approval; no code is written until it is accepted.
- **Date:** 2026-11-30
- **Context documents:** [landscape research](../research/2026-11-30-landscape.md); Leonix blueprint, section 15 (decisions
  D5, D6, D8, D10).

## Context

Consumers of at-least-once deliveries need to apply each message once. The only reliable way, when the effects are database
writes, is to record the message's key **in the same transaction** as those writes, guarded by a unique index. No maintained
.NET library does this for ADO.NET across several databases (see the research). OnceGuard fills that gap.

## Decision

### 1. Scope of 0.1

**In 0.1:**
- One operation: claim a key inside the caller's transaction.
- PostgreSQL and SQL Server.
- Explicit schema management.
- Bounded cleanup of expired keys, with an optional hosted service.

**Not in 0.1:**

| Feature | Why not |
|---|---|
| HTTP Idempotency-Key middleware | `IdempotencyGuard` covers it |
| A leased "execute once" mode, for side effects outside the database | Planned for 0.2 |
| Storing a result for replay | Not needed for the consumer case |
| Oracle and MySQL/MariaDB | Added on request |
| An in-memory store | It can't take part in a database transaction, so it would give false confidence. Unit tests should mock `IOnceGuard` |

### 2. Packages and targets

| Package | Contents | Dependencies |
|---|---|---|
| `Leonix.OnceGuard` | API, options and validation, DI, the storage SPI, logging and metrics, the optional cleanup service | `Microsoft.Extensions.DependencyInjection.Abstractions`, `.Options`, `.Logging.Abstractions`, `.Hosting.Abstractions` |
| `Leonix.OnceGuard.PostgreSql` | Store and schema | `Leonix.OnceGuard`, `Npgsql` |
| `Leonix.OnceGuard.SqlServer` | Store and schema | `Leonix.OnceGuard`, `Microsoft.Data.SqlClient` |

- All packages target `net10.0` only (blueprint decision D8).
- There is no dependency on DbRelay or on any shared Leonix package (D10). Small helpers, such as SQL identifier
  validation, are copied from DbRelay.

### 3. Public API

```csharp
namespace Leonix.OnceGuard;

/// A key is unique within its scope. Scope: 1-100 characters; value: 1-200 characters; neither may contain U+0000.
/// Both are compared ordinally and case-sensitively on every database.
public readonly record struct IdempotencyKey(string Scope, string Value);

public enum ClaimStatus { Claimed, Duplicate, FingerprintMismatch }

/// OriginallyClaimedAt: when the existing claim was made (database clock); null when Status is Claimed.
public readonly record struct ClaimResult(ClaimStatus Status, DateTimeOffset? OriginallyClaimedAt);

public sealed class ClaimOptions
{
    public TimeSpan? Retention { get; init; }               // default: OnceGuardOptions.DefaultRetention
    public ReadOnlyMemory<byte> Fingerprint { get; init; }  // empty: no fingerprint check; at most 64 bytes
}

public interface IOnceGuard
{
    /// Claims key inside transaction, on transaction.Connection. Call it as the first statement of the unit of work.
    ValueTask<ClaimResult> TryClaimAsync(DbTransaction transaction, IdempotencyKey key, CancellationToken cancellationToken = default);
    ValueTask<ClaimResult> TryClaimAsync(DbTransaction transaction, IdempotencyKey key, ClaimOptions options, CancellationToken cancellationToken = default);
}

public interface IOnceGuardMaintenance
{
    /// Deletes up to maxCount expired keys (expires_at <= database now), skipping locked rows. Returns the number deleted.
    Task<int> PurgeExpiredAsync(int maxCount, CancellationToken cancellationToken = default);
}

public interface IOnceGuardSchemaManager
{
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);
    string GetCreateScript();
}

public sealed class OnceGuardOptions
{
    public TimeSpan DefaultRetention { get; set; } = TimeSpan.FromDays(7);   // 1 minute to 3650 days
}

// Registration
services.AddOnceGuard(guard =>
{
    guard.UsePostgreSql(dataSource, pg => { pg.Schema = "onceguard"; pg.TableName = "processed_keys"; });
    guard.Options.DefaultRetention = TimeSpan.FromDays(7);
});
services.AddOnceGuardCleanup(o => { o.Interval = TimeSpan.FromMinutes(10); o.BatchSize = 1000; });   // optional, explicit
```

**Public surface:**
- 0.1 has 11 public types in the core package: `IdempotencyKey`, `ClaimStatus`, `ClaimResult`, `ClaimOptions`, `IOnceGuard`,
  `IOnceGuardMaintenance`, `IOnceGuardSchemaManager`, `OnceGuardOptions`, `OnceGuardCleanupOptions`, `OnceGuardBuilder`
  and the `ServiceCollection` extensions.
- Each provider adds one extension class and one options class (`Schema`, `TableName`, `CommandTimeout`).

**Storage SPI** (namespace `Leonix.OnceGuard.Storage`): public, so others can write providers, following DbRelay's ADR 0003
pattern of capability interfaces.
- `IOnceGuardStore` has three members:
  - `ValidateCallerResources(connection, transaction)`;
  - `TryClaimAsync(connection, transaction, StoreClaim, ct)`;
  - `PurgeExpiredAsync(maxCount, ct)`.
- A provider also implements `IOnceGuardSchemaManager`.
- A storage conformance test suite defines the contract.

### 4. Semantics

| Situation | Result |
|---|---|
| No record for the key | Insert it; `Claimed` |
| A live record (`expires_at` > database now) with the same fingerprint, or with no fingerprint on either side | `Duplicate` |
| A live record with a different fingerprint | `FingerprintMismatch` |
| An expired record that hasn't been purged yet | Take it over (new token, fingerprint and expiry); `Claimed`. The retention period is exactly the deduplication window |
| The caller rolls back | The claim disappears with the rest of the transaction |

- **Retention must exceed the source's redelivery horizon.** A duplicate that arrives after expiry is processed again. The
  docs give a formula for DbRelay (MaxAttempts × the maximum backoff, plus the lease) and for broker retention.
- **Validation, before any SQL runs:**
  - The transaction must not be null or completed.
  - `transaction.Connection` must be open and of the provider's type (`NpgsqlConnection` or `SqlConnection`).
  - Wrapped or profiled connections are rejected, as in DbRelay's known issue K10.

### 5. Storage contract

The default schema is `onceguard` and the default table is `processed_keys`. Names come only from validated configuration
and are always quoted.

**PostgreSQL:**

```sql
CREATE TABLE IF NOT EXISTS "{schema}"."{table}" (
    scope        text        NOT NULL,
    key          text        NOT NULL,
    claim_token  uuid        NOT NULL,
    fingerprint  bytea       NULL,
    claimed_at   timestamptz NOT NULL,
    expires_at   timestamptz NOT NULL,
    CONSTRAINT "{pk}" PRIMARY KEY (scope, key)
);
-- plus an index on expires_at, created inside a catalog check (no table lock on re-runs; DbRelay review KO-03)

INSERT INTO "{schema}"."{table}" AS t (scope, key, claim_token, fingerprint, claimed_at, expires_at)
VALUES ($1, $2, $3, $4, statement_timestamp(), statement_timestamp() + $5)
ON CONFLICT (scope, key) DO UPDATE
   SET claim_token = EXCLUDED.claim_token, fingerprint = EXCLUDED.fingerprint,
       claimed_at = EXCLUDED.claimed_at, expires_at = EXCLUDED.expires_at
 WHERE t.expires_at <= statement_timestamp()
RETURNING claim_token;
```

- If the returned token is ours, the result is `Claimed`.
- Otherwise a `SELECT ... FOR SHARE` reads `fingerprint` and `claimed_at`, which decides between `Duplicate` and
  `FingerprintMismatch`.
- `text` with the default deterministic collation compares byte for byte for equality.

**SQL Server:**
- `scope nvarchar(100)` and `[key] nvarchar(200)`, both `COLLATE Latin1_General_100_BIN2`.
- The primary key is `WITH (IGNORE_DUP_KEY = ON)`, so a duplicate insert produces an informational message, not an error,
  and the caller's transaction survives `XACT_ABORT ON`.
- The claim batch:
  1. `UPDATE ... WHERE expires_at <= SYSUTCDATETIME()` (an expired takeover).
  2. If no row was updated, `INSERT`.
  3. Read the token back with `READCOMMITTEDLOCK`.
- No `SET` statements, because they would change the caller's session. No `MERGE ... HOLDLOCK`, for the reason in DbRelay
  ADR 0007.
- A bounded loop is not needed: there is one `UPDATE` and one `INSERT`. At SNAPSHOT isolation, a takeover conflict raises
  error 3960, which the docs describe as retryable.

**Both providers:**
- Expiry and claim times always use the database clock.
- Purge works in batches (`FOR UPDATE SKIP LOCKED` or `READPAST`) and never blocks claims.

### 6. Concurrency

| Case | Behaviour |
|---|---|
| Two transactions claim one new key | The second waits on the unique index entry until the first ends: `Duplicate` if it committed, `Claimed` if it rolled back |
| The process crashes before commit | The database rolls back the claim and the business writes together |
| Duplicates of one key | Each locks the existing row until its transaction ends, so they serialize. Callers should end the transaction right away |
| PostgreSQL `REPEATABLE READ` or `SERIALIZABLE`; SQL Server `SNAPSHOT` | A concurrent claim can raise `40001` or `3960`. Documented as "retry the unit of work" |
| Lock timeout | OnceGuard sets none, because that would change the caller's session. The docs show how to set one |

### 7. Errors, logging and metrics

- **Errors:**
  - Invalid key or options: `ArgumentException`, before any SQL runs.
  - Completed transaction or closed connection: `InvalidOperationException`.
  - Wrong provider type: `NotSupportedException`.
  - Database errors propagate unchanged.
  - OnceGuard **fails closed**: an error is never reported as `Claimed`.
- **Logging** uses `LoggerMessage` source generation. Key values and fingerprints are never logged; only the scope and a
  SHA-256 prefix of the value.
- **Metrics:** a `Meter` named `Leonix.OnceGuard` with the counters `onceguard.claims` (tagged by status and scope) and
  `onceguard.purged`.

### 8. Implementation phases

| Phase | Scope | Exit criteria |
|---|---|---|
| P1 | Core, the PostgreSQL provider, the conformance suite (blueprint tests T1–T16), docs and a sample. Release `0.1.0-preview.1` | Green on PostgreSQL 15–18. Concurrency and crash tests pass. Quick start compiled in CI |
| P2 | SQL Server, with `XACT_ABORT ON`, RCSI on and off, SNAPSHOT and case-insensitive database collation tests. Release `0.1.0-preview.2` | Green on SQL Server 2019, 2022 and 2025 |
| P3 | A chaos soak paired with DbRelay (forced redeliveries); benchmarks B1–B6. Release `0.1.0` | 0 duplicate effects in a 5-hour soak; benchmarks published with their environment |

## Consequences

- **What OnceGuard gives:** exactly-once *effects* inside the caller's database, from at-least-once delivery. It works with
  DbRelay in the same transaction ("inbox and outbox in one commit"), with no coupling between the two packages.
- **What it does not give:** it guarantees nothing about side effects outside that database. The docs say so on the first
  page.
- **Database growth:** one row per processed message for the retention period. Purge keeps the table bounded.

## Alternatives considered

| Alternative | Rejected because |
|---|---|
| Check, then insert in the application | It races, and it isn't atomic with the business writes |
| Build on `IDistributedCache` | It has no atomic insert-if-absent, and can't join a database transaction |
| A separate store-owned transaction with a leased claim (`IdempotencyGuard`'s model) | Needed only for effects outside the database; planned for 0.2 |
| Storing results in 0.1 | Not needed for consumers; it adds size limits and serialization concerns |
| `Leonix.Core` shared package | Couples every product's release (blueprint decision D10) |

## Open questions for the owner

1. Default names: schema `onceguard` and table `processed_keys`. Change them?
2. Default retention of 7 days?
3. Key limits: scope at most 100 characters, value at most 200 characters, fingerprint at most 64 bytes (enough for SHA-512).
   Enough?
4. Interface name: `IOnceGuard`. The alternative is `IIdempotencyGuard`, which is generic but close to the competing
   package's name.
