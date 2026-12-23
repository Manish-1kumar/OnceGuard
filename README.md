# OnceGuard

**Status: 0.1 and 0.2 are implemented and tested; no package is published yet.** The core package, the PostgreSQL and
SQL Server providers, the leased execute-once mode, the benchmarks and the chaos soak harness are implemented. The
conformance suite runs in CI against real PostgreSQL 15-18 and SQL Server 2019, 2022 and 2025 databases, with RCSI on
and off. Chaos soak runs, including a full 5 h 20 min run on each engine with 2000 messages, show no duplicate
effects. Measured benchmark results are in [docs/performance.md](docs/performance.md).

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

## Documents

| Document | What it covers |
|---|---|
| [Landscape research](docs/research/2026-11-30-landscape.md) | What exists today, and the gap |
| [ADR 0001: scope, API and storage](docs/decisions/0001-scope-api-and-storage.md) | The accepted 0.1 design |
| [Getting started](docs/getting-started.md) | Install, schema, first claim, quick start sample |
| [Configuration](docs/configuration.md) | Options, DI, cleanup service, logging and metrics |
| [Architecture](docs/architecture.md) | Packages, claim flow, storage contract, invariants |
| [Guarantees and tests](docs/reliability.md) | Each guarantee mapped to the test that proves it |
| [Performance](docs/performance.md) | Measured benchmark results (B1-B6) with their environment |
| [Leased mode](docs/leased-mode.md) | Execute-once for side effects outside the database (0.2) |
| [ADR 0003: ASP.NET Core Idempotency-Key](docs/decisions/0003-aspnetcore-idempotency-no-go.md) | Why the HTTP adapter stays gated (no-go for now) |
| [Troubleshooting](docs/troubleshooting.md) | Errors, event IDs, retryable database errors |
| [FAQ](docs/faq.md) | Retention, when not to use it, side effects |
| [Changelog](CHANGELOG.md) | Release history |

Part of [Leonix](https://github.com/leonix-dev). MIT licensed.
