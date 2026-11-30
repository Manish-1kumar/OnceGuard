# OnceGuard: landscape research

| | |
|---|---|
| Date | 2026-11-30 |
| Question | Is there a maintained .NET library that records "this message was processed" **inside the caller's own ADO.NET transaction**, on several databases, without a messaging framework or EF Core? |
| Method | nuget.org search and registration APIs, GitHub API (repositories, source files), and DbRelay's earlier competitor analysis (`DbRelay/docs/competitor-analysis.md`). Every figure was checked on the date above unless marked otherwise |
| Answer | **No.** The closest options are HTTP-only, framework-bound or EF Core-only. The details follow |

## 1. The problem

At-least-once delivery is the norm: DbRelay's outbox, every broker, webhook senders and client retries all redeliver. A consumer
that writes to its database must therefore not apply a message twice.

The common hand-written fix is: check a "processed" table, do the work, insert the key. That pattern fails in two ways:
- **A race:** two concurrent deliveries both pass the check.
- **A crash between the two writes:**
  - If it happens after the business write but before the key insert, the redelivery applies the message twice.
  - If the key is recorded first, in a separate transaction, a failed business write loses the message for good.

The fix is to insert the key as the first statement of the same transaction as the business writes, and let a unique index
arbitrate: the key and the effects then commit or roll back together. That is simple to describe and easy to get subtly wrong:
- duplicate-key errors inside the caller's transaction;
- `XACT_ABORT ON` on SQL Server;
- case-insensitive collations;
- snapshot isolation;
- expiry by the application clock;
- cleanup that races with claims.

DbRelay's documentation already tells users to "deduplicate on `OutboxMessage.Id`", but offers no tool for it.

## 2. Existing options (verified 2026-11-30)

### HTTP Idempotency-Key middleware

| Package | Version and activity | What it is | Can it share the caller's transaction? |
|---|---|---|---|
| `IdempotencyGuard` (+ `.AspNetCore`, `.PostgreSql`, `.SqlServer`, `.Redis`), github.com/lawale/idempotency-guard | 2.1.0, published 2026-11-08; MIT; 2 stars; about 10.5k downloads (core) | ASP.NET Core middleware: fingerprinting, 409 and 422 responses, response replay, a claim TTL, key scope, cleanup | **No.** `IIdempotencyStore.TryClaimAsync(key, fingerprint, claimTtl, ct)` takes no connection or transaction (source checked). Its stores open their own connections, and a claim is a leased token released or completed later |
| `IdempotentAPI` (+ `.AccessCache`, `.Cache.Abstractions`), github.com/ikyriak/IdempotentAPI | 2.6.0 stable; last push 2024-11-09; 331 stars; 13 open issues; depends on Newtonsoft.Json | An ASP.NET Core MVC attribute on a cache | No; cache-based |
| `Delobytes.AspNetCore.Idempotency`, `DKNet.AspCore.Idempotency`, `CoreEx.AspNetCore` | Various | ASP.NET Core filters inside larger frameworks | Not designed for it |

### Consumer-side deduplication (inbox)

| Package | Version and activity | What it is | Gap |
|---|---|---|---|
| `Elarion.Idempotency.EntityFrameworkCore` | 0.5.x previews; Apache-2.0; part of the Elarion framework | A unique-constrained key table with a single-transaction claim and replay | **EF Core only, PostgreSQL only**, and it depends on Elarion's unit of work |
| `Shz.EventBus.Inbox` (+ `.Abstractions`) | 0.2.0, about 1.1k downloads | An inbox for its own event bus | Framework-bound |
| `EricksonLopez.Outbox.Inbox.Events`, `ArkaSoftware.Extensions.MessageBus.MessageInbox`, `Twinbox.Kafka` | Small (98 to 719 downloads) | Inbox add-ons for their own buses | Framework-bound |
| `AWS.Lambda.Powertools.Idempotency` | 3.3.0, about 484k downloads | Idempotency for AWS Lambda, on DynamoDB | Lambda and DynamoDB only |
| MassTransit, Wolverine, CAP (from DbRelay's competitor analysis, not re-checked today) | Mature | Inboxes inside full messaging frameworks | They need the framework, and usually its broker integration |

## 3. The gap

There is no small library that does all of these:
1. Records the key in **the caller's `DbTransaction`** (ADO.NET or Dapper, or EF Core via `GetDbTransaction()`), as the first
   statement, so the key and the business writes commit together.
2. Works on **PostgreSQL and SQL Server first**, then Oracle and MySQL/MariaDB, through one API.
3. Never raises an error inside the caller's transaction for a duplicate, including SQL Server with `XACT_ABORT ON`.
4. Compares keys **byte for byte**. A case-insensitive collation must not merge two different keys, because that loses a
   message silently.
5. Expires keys by the **database clock**, with explicit, bounded cleanup.
6. Needs no messaging framework, broker or EF Core, and pairs with DbRelay without depending on it.

## 4. Evidence of demand, honestly assessed

- **Strong:** every at-least-once consumer needs deduplication, and the DbRelay docs require it. The transactional inbox is a
  well-known pattern, implemented inside every major messaging framework.
- **Moderate:** a LinkedIn conversation about DbRelay (2026-11-30) was about sharing one connection and transaction between
  EF Core, Dapper and the outbox. That is exactly the setting where OnceGuard's claim must also join the caller's
  transaction.
- **Weak or unknown:** no download data shows demand for a standalone library of this kind. The packages above are either
  new or small. **Decision rule:** build 0.1 (PostgreSQL and SQL Server) and measure interest before adding more providers
  or the HTTP integration.

## 5. Naming

- The brief's working name, "IdemGuard", reads as an abbreviation of `IdempotencyGuard`, which is active and covers the
  same HTTP case. It was renamed **OnceGuard** (Leonix blueprint decision D5).
- On 2026-11-30 the nuget.org IDs `Leonix.OnceGuard`, `.PostgreSql`, `.SqlServer` and `.AspNetCore` were free, and so was
  `OnceGuard`.
- GitHub has one repository named `onceguard`, with 0 stars. No trademark search has been done.

## 6. Conclusion

Build OnceGuard 0.1 as a transactional inbox for ADO.NET, on PostgreSQL and SQL Server. Do not build HTTP Idempotency-Key
middleware in 0.1: point HTTP users to `IdempotencyGuard`, and revisit only if OnceGuard can store an HTTP response
atomically with the endpoint's own writes (ADR 0001, "Later").
