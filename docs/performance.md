# Performance

These are measured results, not estimates. Publish the environment with every result, and do not compare numbers
across machines.

## Environment (measured 2026-12-22)

- **Workflow:** `.github/workflows/benchmarks.yml`, run `51158309809` on GitHub Actions.
- **Machine:** GitHub-hosted Linux runner, AMD EPYC 7763 3.15 GHz, 4 logical / 2 physical cores, 15 GiB RAM, Ubuntu 26.04.
- **Runtime:** .NET SDK 10.0.405, .NET 10.0.16, RyuJIT x64, Release.
- **PostgreSQL:** 17.12 (Debian package, Linux).
- **SQL Server:** 2022 RTM-CU28-GDR (16.0.4335.5), Developer Edition, Linux. RCSI on (database default).
- **Driver versions:** Npgsql 11.0.0, Microsoft.Data.SqlClient 8.0.0.

The runner is shared and virtualized. Error columns are wide because the micro-benchmarks use `ShortRun` (1 launch,
3 warmups, 3 iterations) to keep the manual workflow short. Use the numbers for shape (first claim vs duplicate,
overhead, growth), not for precise capacity planning.

## B1: Claim latency (BenchmarkDotNet, ShortRun)

One claim in its own transaction, then rollback. A "duplicate" reads an existing live key.

| Benchmark | Engine | Mean | StdDev | Allocated |
|---|---|---:|---:|---:|
| B1 first claim (new key, rollback) | PostgreSQL | 566.3 μs | 6.19 μs | 5.70 KB |
| B1 duplicate claim (existing key, rollback) | PostgreSQL | 827.1 μs | 5.39 μs | 6.77 KB |
| B1 first claim (new key, rollback) | SQL Server | 1,182.3 μs | 46.92 μs | 9.40 KB |
| B1 duplicate claim (existing key, rollback) | SQL Server | 1,209.6 μs | 38.23 μs | 10.58 KB |

The duplicate path uses a second round trip for the fingerprint read, which explains most of the PostgreSQL gap.

## B2: Overhead against the same business transaction

Same transaction with one business insert, with and without one leading claim (commit).

| Benchmark | Engine | Mean | StdDev | Allocated |
|---|---|---:|---:|---:|
| B2 business transaction without OnceGuard | PostgreSQL | 600.0 μs | 4.25 μs | 3.05 KB |
| B2 business transaction with a claim | PostgreSQL | 986.8 μs | 36.13 μs | 6.98 KB |
| B2 business transaction without OnceGuard | SQL Server | 1,535.6 μs | 46.92 μs | 5.78 KB |
| B2 business transaction with a claim | SQL Server | 2,027.4 μs | 59.32 μs | 13.07 KB |

Added mean per transaction: about 387 μs on PostgreSQL and 492 μs on SQL Server in this environment.

## B3: Contention (16 workers, 30 s per run)

Two workloads: **distinct** keys (every claim is new) and **hot** (all workers claim one key, so duplicates serialize).

| Engine | Workload | Claims/s | Claimed | Duplicate |
|---|---|---:|---:|---:|
| PostgreSQL | distinct | 5,071 | 152,214 | 0 |
| PostgreSQL | hot | 1,419 | 1 | 42,586 |
| SQL Server | distinct | 2,223 | 66,717 | 0 |
| SQL Server | hot | 806 | 1 | 24,194 |

A hot key serializes on its row lock, so throughput there is bounded by how fast each duplicate transaction ends.
End duplicate transactions right away.

## B4: Purge while claims run

1,000,000 expired keys seeded, then purge in batches of 1,000 for 60 s while one claim loop runs.

| Engine | Rows purged | Time | Rate |
|---|---:|---:|---:|
| PostgreSQL | 1,000,000 | 60.0 s | 16,662 rows/s |
| SQL Server | 1,000,000 | 60.0 s | 16,666 rows/s |

Purge uses `FOR UPDATE SKIP LOCKED` (PostgreSQL) and `READPAST` (SQL Server), so it does not block claims.

## B5: Allocations per claim

From the `MemoryDiagnoser` column in B1 and B2: 5.7–6.77 KB per claim on PostgreSQL and 9.4–10.58 KB per claim on
SQL Server, including the transaction, command, parameter and logging objects. Keep these in mind when a release
changes them.

## B6: Table size effect (duplicate path, 1,000 samples)

1,000 duplicate claims, each in its own rolled-back transaction, after seeding 10,000 / 1,000,000 / 10,000,000 live
keys.

| Engine | 10,000 rows | 1,000,000 rows | 10,000,000 rows |
|---|---:|---:|---:|
| PostgreSQL | 0.854 ms/claim | 0.862 ms/claim | 0.910 ms/claim |
| SQL Server | 0.669 ms/claim | 0.823 ms/claim | 0.882 ms/claim |

The primary key lookup keeps the duplicate path close to flat up to 10 million rows.

## Reproduce

Run the **Benchmarks** workflow manually in GitHub Actions (`.github/workflows/benchmarks.yml`), or run locally
against real databases:

```bash
export ONCEGUARD_BENCH_POSTGRES="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=onceguard_bench"
export ONCEGUARD_BENCH_SQLSERVER="Server=localhost,1433;User ID=sa;Password=<password>;TrustServerCertificate=true;Database=onceguard_bench"

dotnet run -c Release --project benchmarks/Leonix.OnceGuard.Benchmarks -- --filter '*' --exporters json markdown
dotnet run -c Release --project benchmarks/Leonix.OnceGuard.Benchmarks -- --throughput b3 distinct 30
dotnet run -c Release --project benchmarks/Leonix.OnceGuard.Benchmarks -- --throughput b4 1000000 60
dotnet run -c Release --project benchmarks/Leonix.OnceGuard.Benchmarks -- --throughput b6 10000000 1000
```

The throughput harness uses PostgreSQL when `ONCEGUARD_BENCH_POSTGRES` is set and is not empty; otherwise it uses
SQL Server. Clear the other variable to select an engine.
