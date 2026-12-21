# Configuration

## Registration

```csharp
// PostgreSQL
services.AddOnceGuard(guard =>
{
    guard.UsePostgreSql(dataSource, pg =>
    {
        pg.Schema = "onceguard";          // default
        pg.TableName = "processed_keys";  // default
        pg.CommandTimeout = TimeSpan.FromSeconds(30);
    });
    guard.Options.DefaultRetention = TimeSpan.FromDays(7);
});

// SQL Server
services.AddOnceGuard(guard =>
{
    guard.UseSqlServer(connectionString, sql =>
    {
        sql.Schema = "onceguard";          // default
        sql.TableName = "processed_keys";  // default
        sql.CommandTimeout = TimeSpan.FromSeconds(30);
    });
});
```

`AddOnceGuard` registers `IOnceGuard`, `IOnceGuardMaintenance`, `IOnceGuardSchemaManager` and `OnceGuardOptions` as
singletons. Configure exactly one provider. Options are validated when the method returns, so misconfiguration fails at
startup. The SQL Server connection string is never logged.

| Option | Default | Limits |
|---|---|---|
| `OnceGuardOptions.DefaultRetention` | 7 days | 1 minute to 3650 days |
| `OnceGuardOptions.DefaultLeaseDuration` | 30 s | 1 second to 1 hour |
| `ClaimOptions.Retention` | `DefaultRetention` | 1 minute to 3650 days |
| `ClaimOptions.Fingerprint` | empty | at most 64 bytes |
| `LeaseOptions.LeaseDuration` | `DefaultLeaseDuration` | 1 second to 1 hour |
| `LeaseOptions.Retention` | `DefaultRetention` | 1 minute to 3650 days |
| `LeaseOptions.Fingerprint` | empty | at most 64 bytes |
| `IOnceGuardLeases.CompleteAsync` result | empty | at most 65,536 bytes |
| `OnceGuardPostgreSqlOptions.Schema` | `onceguard` | 1-63 chars: letter or `_`, then letters, digits, `_` |
| `OnceGuardPostgreSqlOptions.TableName` | `processed_keys` | same |
| `OnceGuardPostgreSqlOptions.CommandTimeout` | 30 s | 1 second to 1 hour |
| `OnceGuardSqlServerOptions.Schema` | `onceguard` | 1-128 chars: letter or `_`, then letters, digits, `_` |
| `OnceGuardSqlServerOptions.TableName` | `processed_keys` | same |
| `OnceGuardSqlServerOptions.CommandTimeout` | 30 s | 1 second to 1 hour |

Hostile or invalid identifiers are rejected with `ArgumentException` before any SQL runs. Generated constraint and index
names stay within the database's identifier limit (63 characters on PostgreSQL, 128 on SQL Server); long names get a
hash suffix.

## Key limits

A key is `(Scope, Value)`:

- Scope: 1 to 100 characters.
- Value: 1 to 200 characters.
- Neither may contain U+0000.
- Both are compared ordinally and case-sensitively on every database.

## Cleanup service

Expired keys are re-claimable immediately. Purging them only keeps the table small. Purge is explicit: call
`IOnceGuardMaintenance.PurgeExpiredAsync(maxCount, ct)` yourself, or register the hosted service (there is no hidden
background work):

```csharp
services.AddOnceGuardCleanup(o =>
{
    o.Interval = TimeSpan.FromMinutes(10); // default; 1 second to 24 hours
    o.BatchSize = 1000;                    // default; 1 to 100,000
});
```

The service purges once when it starts and then on each interval. Purge skips locked rows (`FOR UPDATE SKIP LOCKED` on
PostgreSQL, `READPAST` on SQL Server), so it never blocks a claim. A failed purge is logged (event ID 1003) and retried
at the next interval.

## Logging and metrics

- Logging uses `LoggerMessage` source generation. Key values and fingerprints are never logged; only the scope and the
  first 8 bytes of the SHA-256 hash of the value.
- Event IDs: `1001` claim evaluated (Debug), `1002` expired keys purged (Debug), `1003` purge failed (Error), `1004`
  lease evaluated (Debug).
- Metrics: meter `Leonix.OnceGuard`.
  - `onceguard.claims` (counter), tags `status` and `scope`.
  - `onceguard.leases` (counter), tags `status` and `scope`.
  - `onceguard.purged` (counter).

## Schema management

- `IOnceGuardSchemaManager.EnsureCreatedAsync()` creates the schema, table and index if they do not exist. It is
  idempotent and never drops or rewrites data.
- `GetCreateScript()` returns the same idempotent script.
- The index on `expires_at` is created only when the catalog shows it is missing, so a re-run takes no table lock.
