# OnceGuard

**Status: in design.** Nothing is published yet.

OnceGuard makes at-least-once deliveries safe to process. Its consumers record each message's key **in the same database
transaction as their own writes**, so the key and the effects commit, or roll back, together:

- A duplicate delivery sees the key and skips the work.
- A concurrent duplicate waits for the first one to finish.
- A crash leaves nothing behind, so the redelivered message is processed normally.

It is planned for ADO.NET and Dapper, on PostgreSQL and SQL Server first. It needs no messaging framework or EF Core. It
works alongside [DbRelay](https://github.com/leonix-dev/dbrelay)'s transactional outbox in the same transaction, without
depending on it.

**What it is not:**
- Not HTTP Idempotency-Key middleware. For that, see `IdempotencyGuard`.
- No guarantee for side effects outside your database.

| Document | |
|---|---|
| [Landscape research](docs/research/2026-11-30-landscape.md) | What exists today, and the gap |
| [ADR 0001: scope, API and storage](docs/decisions/0001-scope-api-and-storage.md) | The proposed 0.1 design, waiting for approval |

Part of [Leonix](https://github.com/leonix-dev). MIT licensed.
