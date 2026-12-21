# Leonix.OnceGuard.PostgreSql

PostgreSQL provider for [Leonix.OnceGuard](https://www.nuget.org/packages/Leonix.OnceGuard): the Npgsql store, schema
manager and schema script.

```csharp
builder.Services.AddOnceGuard(guard =>
{
    guard.UsePostgreSql(dataSource, pg =>
    {
        pg.Schema = "onceguard";            // default
        pg.TableName = "processed_keys";    // default
    });
});

await app.Services.GetRequiredService<IOnceGuardSchemaManager>().EnsureCreatedAsync();
```

- Keys compare byte for byte with the default deterministic collation.
- Expiry and claim times use the PostgreSQL clock (`statement_timestamp()`).
- Purge uses `FOR UPDATE SKIP LOCKED` and never blocks claims.
- Requires `NpgsqlConnection` and `NpgsqlTransaction` as the caller's connection and transaction.

Supports .NET 10 and PostgreSQL 15 to 18. MIT licensed. Part of [Leonix](https://github.com/leonix-dev).
