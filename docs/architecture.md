# Architecture

## Packages

| Package | Contents | Depends on |
|---|---|---|
| `Leonix.OnceGuard` | API, validation, options, DI, storage SPI, logging, metrics, optional cleanup service | Microsoft.Extensions abstractions |
| `Leonix.OnceGuard.PostgreSql` | Npgsql store and schema manager | `Leonix.OnceGuard`, `Npgsql` |
| `Leonix.OnceGuard.SqlServer` | Microsoft.Data.SqlClient store and schema manager | `Leonix.OnceGuard`, `Microsoft.Data.SqlClient` |

Tools in the repository (not packages): `benchmarks/Leonix.OnceGuard.Benchmarks` (B1-B6) and
`soak/Leonix.OnceGuard.Soak` (T17 with DbRelay).

All packages target `net10.0` only. There is no dependency on DbRelay or on a shared Leonix package.

## Claim flow

1. Validate the key, options, fingerprint, transaction and connection. No SQL has run yet.
2. Generate a random claim token (`Guid`).
3. Run the provider's claim statement on the caller's connection and transaction: insert a new row, or take over an
   expired row.
4. If the returned token is ours, the result is `Claimed`.
5. Otherwise a read returns the stored fingerprint and claim time, which decides between `Duplicate` and
   `FingerprintMismatch`.

Token read-back is used on every database, so the result does not depend on affected-row counts.

## Storage SPI

`Leonix.OnceGuard.Storage.IOnceGuardStore` is public so others can write providers:

- `ValidateCallerResources(connection, transaction)`
- `TryClaimAsync(connection, transaction, StoreClaim, ct)`
- `PurgeExpiredAsync(maxCount, ct)`

A provider also implements `IOnceGuardSchemaManager`. The conformance suite in
`tests/Leonix.OnceGuard.Storage.Conformance` defines the contract.

## PostgreSQL storage

- Schema `onceguard`, table `processed_keys` (both configurable and quoted).
- Columns: `scope text`, `key text`, `claim_token uuid`, `fingerprint bytea NULL`, `claimed_at timestamptz`,
  `expires_at timestamptz`; primary key `(scope, key)`.
- `text` compares byte for byte with the default deterministic collation.
- The claim is one `INSERT ... ON CONFLICT (scope, key) DO UPDATE ... WHERE t.expires_at <= statement_timestamp()
  RETURNING claim_token`. A live row is left alone and no row is returned.
- A duplicate is read with `SELECT ... FOR SHARE`, which locks the row until the caller's transaction ends.
- All times use `statement_timestamp()` (database clock).
- Purge uses `FOR UPDATE SKIP LOCKED` in bounded batches.

## SQL Server storage

- Schema `onceguard`, table `processed_keys` (both configurable and bracket-quoted).
- Columns: `[scope] nvarchar(100) COLLATE Latin1_General_100_BIN2`, `[key] nvarchar(200) COLLATE
  Latin1_General_100_BIN2`, `claim_token uniqueidentifier`, `fingerprint varbinary(64) NULL`, `claimed_at
  datetimeoffset(7)`, `expires_at datetimeoffset(7)`.
- The primary key `([scope], [key])` is grouped and uses `WITH (IGNORE_DUP_KEY = ON)`. A duplicate insert is an
  informational message, never an error. It does not doom a transaction under `XACT_ABORT ON`.
- The claim is one batch (one round trip): `UPDATE ... WHERE expires_at <= SYSDATETIMEOFFSET()` takes over an expired
  row, `INSERT` adds a new row, then `SELECT claim_token, fingerprint, claimed_at` reads the row back. The inserted
  token decides between `Claimed` and the existing row.
- The binary collation makes keys case-sensitive even when the database default collation is case-insensitive.
- All times use `SYSDATETIMEOFFSET()` (database clock).
- Purge uses `WITH (UPDLOCK, READPAST, ROWLOCK)` and `TOP (@maxCount)` in bounded batches.
- Under `SNAPSHOT` isolation, a concurrent expired takeover can raise update conflict 3960. Retry the unit of work.

## Leased execute-once mode (0.2)

- A second table `<table>_leases` holds state (`0` in progress, `1` completed), a fencing lock token, the fingerprint,
  the raw result (at most 65,536 bytes), `locked_until`, `started_at`, `completed_at` and `expires_at`.
- Acquire inserts a new row or takes over a row whose lease expired (`expires_at <= database now` or `locked_until <=
  database now`), in one statement on PostgreSQL and one batch on SQL Server. Otherwise it reads the existing row back
  and returns `InProgress` or `Completed`.
- Completion and release are fenced in the SQL `WHERE` clause: the row must still carry the caller's lock token, an
  in-progress state and a live `locked_until`. If no row changes, the call throws `InvalidOperationException`.
- See [ADR 0002](decisions/0002-leased-execute-once.md) and the [leased mode guide](leased-mode.md).

## Invariants

- OnceGuard never commits, rolls back, disposes or changes the caller's transaction or session (no `SET` statements, no
  lock timeout).
- No error is raised inside the caller's transaction for an expected outcome.
- Validation order: `ArgumentException` for bad input, `ArgumentNullException` for null arguments,
  `InvalidOperationException` for a completed transaction or closed connection, `NotSupportedException` for a wrapped
  connection or another provider, then the provider's `DbException` unchanged.
- Fails closed: a store error is never reported as `Claimed`.

## Logging and metrics

See [Configuration](configuration.md#logging-and-metrics).
