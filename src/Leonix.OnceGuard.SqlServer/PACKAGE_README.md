# Leonix.OnceGuard.SqlServer

SQL Server provider for [Leonix.OnceGuard](https://www.nuget.org/packages/Leonix.OnceGuard). It adds a
Microsoft.Data.SqlClient store and schema manager, so a consumer can claim an idempotency key inside its own SQL Server
transaction.

```csharp
services.AddOnceGuard(guard =>
{
    guard.UseSqlServer(connectionString, sql =>
    {
        sql.Schema = "onceguard";          // default
        sql.TableName = "processed_keys";  // default
        sql.CommandTimeout = TimeSpan.FromSeconds(30);
    });
});

await app.Services.GetRequiredService<IOnceGuardSchemaManager>().EnsureCreatedAsync();
```

## Guarantees

- A duplicate insert uses `IGNORE_DUP_KEY = ON`, so a duplicate never raises an error inside your transaction, including
  with `XACT_ABORT ON`.
- Keys use a binary collation (`Latin1_General_100_BIN2`), so `Abc` and `abc` are distinct even with a case-insensitive
  database default.
- Time comparisons use `SYSDATETIMEOFFSET()`.
- OnceGuard never commits, rolls back, disposes or changes the settings of your transaction or session.
- Purge uses `READPAST`, so it skips locked rows and never blocks claims.

Requires .NET 10. Read the [documentation](https://github.com/leonix-dev/onceguard/tree/main/docs) for limitations:
wrapped or profiled connections are not supported, and `SNAPSHOT` isolation can raise update conflict 3960 on a
concurrent expired takeover.

MIT licensed. Part of [Leonix](https://github.com/leonix-dev).
