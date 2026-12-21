# Troubleshooting

## Errors

| Error | Cause | Fix |
|---|---|---|
| `ArgumentException` with `ParamName = "key"` | Scope or value is empty, too long, or contains U+0000 | Fix the key. Limits: scope 100, value 200 characters |
| `ArgumentException` with `ParamName = "Schema"` / `"TableName"` | Identifier is not `[A-Za-z_][A-Za-z0-9_]*` within the limit (63 characters on PostgreSQL, 128 on SQL Server) | Use a valid identifier |
| `ArgumentException` with `ParamName = "options"` | Fingerprint is longer than 64 bytes, or retention is outside 1 minute to 3650 days | Use a hash such as SHA-256 (32 bytes), or SHA-512 (64 bytes) |
| `InvalidOperationException` "The transaction has completed or was disposed" | The transaction was committed, rolled back or disposed before the claim | Claim on an open transaction |
| `InvalidOperationException` "The transaction's connection is not open" | The connection is closed or broken | Open the connection first |
| `NotSupportedException` | The connection or transaction is wrapped, profiled, or from another provider | Pass the raw `NpgsqlConnection`/`NpgsqlTransaction` or `SqlConnection`/`SqlTransaction` |
| `PostgresException` `40001` (serialization failure) | Concurrent claims under PostgreSQL REPEATABLE READ or SERIALIZABLE, or a concurrent expired takeover | Retry the whole unit of work |
| PostgreSQL `23505` or SQL Server `2601`/`2627` (duplicate key) | Not expected: PostgreSQL uses `ON CONFLICT` and SQL Server uses `IGNORE_DUP_KEY = ON`; neither raises an error | Report it as a bug |
| SQL Server `3960` (update conflict) | Concurrent expired takeover under `SNAPSHOT` isolation | Retry the whole unit of work |
| `OperationCanceledException` | The caller's token was cancelled | The transaction is left to the caller |

Database errors and timeouts propagate unchanged. OnceGuard fails closed: an error is never reported as `Claimed`.

## Leased mode errors

| Error | Cause | Fix |
|---|---|---|
| `InvalidOperationException` "The lease expired or is held by another owner" | The lease duration passed, another worker took over, or the token is stale | Do not reuse the result. Acquire again; use a longer `LeaseDuration` if calls are normally slow |
| `ArgumentException` with `ParamName = "result"` | The serialized result is larger than 65,536 bytes | Store a smaller result (for example an identifier or status) and fetch the rest separately |
| `ArgumentException` with `ParamName = "lockToken"` | An empty lock token was passed | Pass the token returned by `TryAcquireAsync` |
| `LeaseStatus.InProgress` with `LockedUntil` | Another worker owns a live lease | Retry later, after `LockedUntil` |

## Waiting on a duplicate

A duplicate waits for the transaction that holds the key, and it locks the existing row until its own transaction ends.
Callers should end the transaction right away after a duplicate.

OnceGuard sets no lock timeout, because that would change the caller's session. Set one yourself before the transaction:

PostgreSQL:

```sql
SET LOCAL lock_timeout = '5s';
```

SQL Server:

```sql
SET LOCK_TIMEOUT 5000;
```

## Locking and deadlocks

A deadlock is possible only when one unit of work claims several keys in different orders. Claim keys in a consistent
order. The database chooses the victim, which gets the normal error.

## Logging

| Event ID | Level | Meaning |
|---|---|---|
| 1001 | Debug | Claim evaluated: scope, key hash (16 hex chars), status |
| 1002 | Debug | Expired keys purged (count) |
| 1003 | Error | Cleanup purge failed; retried at the next interval |
| 1004 | Debug | Lease evaluated: scope, key hash (16 hex chars), status |

Key values and fingerprints never appear in logs. The hash is the first 8 bytes of the SHA-256 of the value, as hex.

## The cleanup service did not start

The cleanup service is not registered by default. Call `services.AddOnceGuardCleanup()` after `AddOnceGuard`. Without it,
call `IOnceGuardMaintenance.PurgeExpiredAsync` from your own scheduler.
