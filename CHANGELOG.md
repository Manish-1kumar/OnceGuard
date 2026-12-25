# Changelog

All notable changes to OnceGuard are documented in this file. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the project uses [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Changed

- The security policy and package metadata now use the `leonix-dev` organization at
  https://github.com/leonix-dev/onceguard.

### Added

- Core package `Leonix.OnceGuard`: `IOnceGuard`, `IOnceGuardMaintenance`, `IOnceGuardSchemaManager`,
  `IdempotencyKey`, `ClaimStatus`, `ClaimResult`, `ClaimOptions`, `OnceGuardOptions`, `OnceGuardCleanupOptions`,
  `OnceGuardBuilder`, DI registration (`AddOnceGuard`, `AddOnceGuardCleanup`), logging with source-generated
  `LoggerMessage` (event IDs 1001-1003), metrics (`Leonix.OnceGuard` meter: `onceguard.claims`, `onceguard.purged`),
  the storage SPI (`Leonix.OnceGuard.Storage.IOnceGuardStore`) and the optional cleanup hosted service.
- PostgreSQL provider `Leonix.OnceGuard.PostgreSql`: Npgsql store, schema manager, idempotent create script with a
  catalog-checked `expires_at` index, bounded purge with `FOR UPDATE SKIP LOCKED`.
- SQL Server provider `Leonix.OnceGuard.SqlServer`: Microsoft.Data.SqlClient store, schema manager, idempotent create
  script with a catalog-checked `expires_at` index, bounded purge with `READPAST`, binary collation
  (`Latin1_General_100_BIN2`) keys and an `IGNORE_DUP_KEY = ON` primary key so duplicates never raise an error,
  including with `XACT_ABORT ON`. Claim is one batch and one round trip.
- Unit tests (`tests/Leonix.OnceGuard.Tests`), the shared storage conformance suite
  (`tests/Leonix.OnceGuard.Storage.Conformance`: T1-T6, T9-T14), PostgreSQL tests (T8, T12, T13, T15, T16), SQL Server
  tests (T7, T8, T12, T13, T15, T16), and the crash worker (`tests/Leonix.OnceGuard.CrashWorker`).
- CI compatibility jobs: PostgreSQL 15, 16 and 18; SQL Server 2019, 2022 and 2025 with RCSI on and off.
- Quick start sample (`samples/QuickStart.Sample`) and documentation.
- Build setup from the Leonix product template: central package management, analyzers with warnings as errors, CI and
  publishing workflows, Dependabot.

### Added (0.2, leased execute-once mode)

- `IOnceGuardLeases` with `TryAcquireAsync`, `CompleteAsync` and `ReleaseAsync`; `LeaseStatus`, `LeaseResult` and
  `LeaseOptions` (lease duration, retention, fingerprint). `OnceGuardOptions.DefaultLeaseDuration` (30 s default, 1 s to
  1 h).
- Storage capability SPI `Leonix.OnceGuard.Storage.IOnceGuardLeaseStore` and a second table `<table>_leases` per schema,
  created by the same idempotent `EnsureCreatedAsync` script and purged within the same `maxCount` budget.
- Fencing by lock token in the SQL `WHERE` clause, lease expiry by the database clock, and a stored result of at most
  65,536 bytes (raw bytes; no type names). Logging event ID 1004 and the meter counter `onceguard.leases`.
- Shared lease conformance suite (`OnceGuardLeaseConformanceTests`: L1-L4) and unit tests for validation, semantics and
  log safety.
- ADR 0002 and the leased mode guide (`docs/leased-mode.md`).

### Added (0.1, P3 tooling)

- Benchmarks project `benchmarks/Leonix.OnceGuard.Benchmarks`: BenchmarkDotNet micro-benchmarks B1 (first and duplicate
  claim), B2 (overhead against the same business transaction) and B5 (allocations), plus a throughput harness for B3
  (contention), B4 (purge while claims run) and B6 (table size).
- Chaos soak harness `soak/Leonix.OnceGuard.Soak` with DbRelay 0.4.1: produce, kill consumer processes at random between
  commit and acknowledgement, drain, verify the sink has each message exactly once (test T17). Manual workflow
  `.github/workflows/soak.yml`.

### Added (verification, 2026-12-22)

- CI runs the full suite against real PostgreSQL 15, 16 and 18 and SQL Server 2019, 2022 and 2025 with RCSI on and off,
  and packs the three packages.
- T8 concurrent isolation tests: PostgreSQL REPEATABLE READ and SERIALIZABLE raise `40001`; SQL Server SNAPSHOT raises
  `3960` on an expired takeover.
- Manual **Benchmarks** workflow (`.github/workflows/benchmarks.yml`) for B1-B6 against both engines, with published
  results and environment in `docs/performance.md`.
- Soak workflow: short runs (200 messages, 60 s of chaos) and full 5 h 20 min runs (2000 messages, 19200 s of chaos)
  pass on PostgreSQL and SQL Server. Full runs finished on 2026-12-23 (runs `51147004181` and `51147045546`): sink rows
  2000, distinct messages 2000, expected 2000: PASS.
- ADR 0003 records the no-go decision for the ASP.NET Core Idempotency-Key adapter (phase P5 stays gated).

### Known gaps

- No package is published to nuget.org yet.
