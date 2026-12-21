# FAQ

## What does OnceGuard guarantee?

Exactly-once *effects* inside the caller's database, from at-least-once *delivery*: the idempotency key and the business
writes commit or roll back together.

It guarantees nothing about side effects outside that database.

## How do I choose the retention?

Retention is the exact deduplication window. A duplicate that arrives after `expires_at` (database clock) is processed
again. Retention must exceed the source's redelivery horizon.

- **DbRelay:** `MaxAttempts x maximum backoff + lease duration`. Add a safety margin for worker restarts.
- **A broker:** the topic or queue retention (the longest time an old message can be redelivered), plus a margin.

The default is 7 days. The allowed range is 1 minute to 3650 days.

## Do I need to call `PurgeExpiredAsync`?

No, for correctness: expired keys are re-claimable even before they are purged. Yes, to keep the table small. Register
`AddOnceGuardCleanup` or schedule `PurgeExpiredAsync` yourself. Purge never blocks claims.

## What should the key be?

`(scope, value)`, for example `("billing.order-placed", messageId)`. Scope names the kind of work; value identifies the
message. Both are compared case-sensitively.

## What is the fingerprint for?

It detects a reused key with different content: for example, a producer bug that reuses an identifier for a changed
payload. If a live claim has a fingerprint and the new claim has a different one, the result is `FingerprintMismatch`.
If either side has no fingerprint, the result is `Duplicate`.

## What happens if the process crashes after the claim?

The database rolls back the claim and the business writes together. The redelivered message is processed normally.

## Does OnceGuard work with EF Core?

It works through `Database.CurrentTransaction.GetDbTransaction()`, but it is designed for ADO.NET and Dapper.

## Does it work with DbRelay?

Yes. Both use the caller's connection and transaction. Claim the key, run your writes, enqueue the outbox message and
commit once. There is no dependency between the two packages.

## How do I make an external side effect safe (payment call, email)?

Use the [leased mode](leased-mode.md) from 0.2 together with the external system's own idempotency key. Claim mode
cannot make an effect outside the database exactly-once.

## Can I store a result and replay it?

Yes, in leased mode: `CompleteAsync` stores raw bytes up to 65,536 bytes, and a later `TryAcquireAsync` returns them in
`LeaseResult.Result`. OnceGuard does not serialize or deserialize the bytes and never stores type names.

## Why is there no in-memory store?

It cannot take part in a database transaction, so it would give false confidence. Unit-test your handlers against
`IOnceGuard` instead.

## Which databases are supported?

PostgreSQL and SQL Server in 0.1. Oracle and MySQL/MariaDB only when requested.
