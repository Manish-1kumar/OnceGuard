# Getting started

OnceGuard records an idempotency key inside **your** database transaction. The key and your business writes commit, or
roll back, together.

**When to use it:** your consumer receives at-least-once deliveries (DbRelay, a broker, a webhook queue) and the effects
of the message are writes to the same database.

**When not to use it:** the side effect is outside your database (a payment API call, an email), or duplicates are
harmless in your system.

## 1. Install

```shell
dotnet add package Leonix.OnceGuard
dotnet add package Leonix.OnceGuard.PostgreSql   # or Leonix.OnceGuard.SqlServer
```

## 2. Register

```csharp
using Leonix.OnceGuard;
using Leonix.OnceGuard.PostgreSql;

builder.Services.AddOnceGuard(guard =>
{
    guard.UsePostgreSql(dataSource);      // schema "onceguard", table "processed_keys"
    guard.Options.DefaultRetention = TimeSpan.FromDays(7);
});
```

For SQL Server, use `guard.UseSqlServer(connectionString)` with `Leonix.OnceGuard.SqlServer`.

## 3. Create the schema

Schema creation is explicit. Nothing migrates silently. Call it once at startup; it is idempotent.

```csharp
var schema = app.Services.GetRequiredService<IOnceGuardSchemaManager>();
await schema.EnsureCreatedAsync();
```

To review the SQL first, call `schema.GetCreateScript()`.

## 4. Claim inside your transaction

```csharp
var guard = app.Services.GetRequiredService<IOnceGuard>();

await using var connection = await dataSource.OpenConnectionAsync(ct);
await using var transaction = await connection.BeginTransactionAsync(ct);

// Claim first, as the first statement of the unit of work.
var claim = await guard.TryClaimAsync(
    transaction,
    new IdempotencyKey("billing.order-placed", messageId.ToString("N")),
    ct);

if (claim.Status is ClaimStatus.Duplicate)
{
    return; // processed before: skip the work
}

// Business writes on the same connection and transaction.
await using (var insert = connection.CreateCommand())
{
    insert.Transaction = transaction;
    insert.CommandText = "INSERT INTO billing.invoices (id, amount) VALUES (@id, @amount)";
    // ... parameters ...
    await insert.ExecuteNonQueryAsync(ct);
}

// Optional: enqueue an outbox message on the same transaction (DbRelay).
await transaction.CommitAsync(ct); // the key and the invoice commit together
```

## 5. Run the sample

The quick start sample is compiled in CI and is the source of the snippet above.

```shell
export ONCEGUARD_SAMPLE_CONNECTION="Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=onceguard_sample"
dotnet run --project samples/QuickStart.Sample
```

## Next steps

- Choose your retention with the [retention formula](faq.md#how-do-i-choose-the-retention).
- Turn on [cleanup](configuration.md#cleanup-service) so the table stays bounded.
- Read the [guarantees](reliability.md) and their limitations.
