# Guarantees and tests

Each guarantee is mapped to the test that proves it. Database tests run in
`tests/Leonix.OnceGuard.Storage.Conformance` (shared, run unchanged by every provider), in
`tests/Leonix.OnceGuard.PostgreSql.Tests` and in `tests/Leonix.OnceGuard.SqlServer.Tests`
(provider-specific). Logic that needs no database runs in `tests/Leonix.OnceGuard.Tests`.

| ID | Scenario | Where | Status |
|---|---|---|---|
| T1 | Claim and commit; a new transaction gets `Duplicate` | Conformance | Written |
| T2 | Claim and roll back; the next claim gets `Claimed` | Conformance | Written |
| T3 | Concurrent claims, first commits: the second waits, then gets `Duplicate` | Conformance | Written |
| T4 | Concurrent claims, first rolls back: the second gets `Claimed` | Conformance | Written |
| T5 | 16 workers x 1,000 keys x 3 deliveries: every business row exists exactly once | Conformance | Written |
| T6 | Keys compare case-sensitively (`Abc` and `abc` are distinct) | Conformance | Written |
| T7 | SQL Server with `XACT_ABORT ON`: a duplicate leaves the transaction committable | SQL Server tests | Written |
| T8 | Isolation levels: each documented outcome is asserted | PostgreSQL: READ COMMITTED, REPEATABLE READ, SERIALIZABLE (concurrent claim raises `40001` under REPEATABLE READ and SERIALIZABLE). SQL Server: READ COMMITTED (RCSI on and off) and SNAPSHOT (concurrent expired takeover raises `3960`) | Written (sequential and concurrent) |
| T9 | Fingerprint rules: same fingerprint gives `Duplicate`, different gives `FingerprintMismatch`, missing on either side gives `Duplicate` | Conformance and unit tests | Written |
| T10 | After `expires_at` (database clock) the key can be claimed again | Conformance | Written |
| T11 | Purge deletes only expired keys, respects `maxCount`, skips locked rows | Conformance | Written |
| T12 | `EnsureCreatedAsync` is idempotent; hostile names are rejected; long names fit | Conformance, provider tests, unit tests | Written |
| T13 | Completed transaction and wrapped transaction are rejected | Conformance, provider tests | Written |
| T14 | Pre-cancelled token cancels the claim and leaves the transaction usable | Conformance | Written |
| T15 | Crash child process before commit leaves no key and no business row | Provider tests (`tests/Leonix.OnceGuard.CrashWorker`) | Written |
| T16 | Caller session settings (lock timeout, isolation level) are unchanged after a claim | Provider tests | Written |
| T17 | Chaos soak paired with DbRelay: no duplicate effects | Soak harness (`soak/Leonix.OnceGuard.Soak`, manual workflow `soak.yml`) | Written; short runs (200 messages, 60 s chaos) and full 5 h 20 min runs (2000 messages, 19200 s chaos) pass in CI on both engines |
| T18 | No key values and no fingerprints in log output | Unit tests | Written |

### Leased execute-once mode (0.2)

| ID | Scenario | Where | Status |
|---|---|---|---|
| L1 | Acquire, another caller gets `InProgress`, complete, then `Completed` replays the stored result | Conformance | Written |
| L2 | An expired lease is taken over; the old lock token is fenced out of completion | Conformance | Written |
| L3 | Release frees the lease; a stale token cannot complete or release | Conformance | Written |
| L4 | A completed key with a different fingerprint gives `FingerprintMismatch` | Conformance | Written |

Lease crash outcome: a crash before the acquire commit rolls back the lease row; a crash after the acquire commit leaves
a lease that expires by the database clock and is taken over with a new token (L2). Unit tests cover validation, result
size, empty tokens, lost-lease errors and log safety.

### Benchmarks and soak

- B1, B2, B5: `benchmarks/Leonix.OnceGuard.Benchmarks` (BenchmarkDotNet, real database, memory diagnoser).
- B3, B4, B6: `--throughput b3|b4|b6` in the same project.
- T17: `soak/Leonix.OnceGuard.Soak run <postgres|sqlserver> <count> <chaos-seconds>`; `.github/workflows/soak.yml`
runs it manually (5 h 20 min = 19200 seconds).
- Results: [performance.md](performance.md) records the measured B1-B6 environment and numbers from the manual
  **Benchmarks** workflow (`.github/workflows/benchmarks.yml`).

**CI evidence:** every push runs the full suite against real PostgreSQL 15, 16 and 18 and SQL Server 2019, 2022 and
2025 with RCSI on and off (`.github/workflows/ci.yml`). Short soak runs (200 messages, 60 s of consumer kills) pass on
both engines. Full 5 h 20 min soak runs (2000 messages, 19200 s of consumer kills) finished with success on 2026-12-23:
run `51147004181` on PostgreSQL and run `51147045546` on SQL Server. Both verify output
`sink rows 2000, distinct messages 2000, expected 2000: PASS`.

## Concurrent isolation outcomes

These outcomes are asserted by the concurrent T8 tests in the PostgreSQL and SQL Server test projects. The error
propagates unchanged; the caller retries the whole unit of work.

- PostgreSQL REPEATABLE READ and SERIALIZABLE: a concurrent claim of the same key raises serialization error `40001`.
- SQL Server SNAPSHOT: a concurrent expired takeover raises update conflict `3960`.
- SQL Server READ COMMITTED (RCSI on and off): the second claim waits and then gets `Duplicate` or `Claimed` (T3, T4).
