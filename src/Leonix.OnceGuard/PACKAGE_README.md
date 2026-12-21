# Leonix.OnceGuard

Duplicate-safe message processing. Claim an idempotency key inside your own database transaction, so the key and your
business writes commit or roll back together.

- A duplicate delivery sees the key and skips the work.
- A concurrent duplicate waits for the first transaction to end.
- A crash rolls back both, so the redelivered message is processed normally.

This package is the core: API, options, DI, logging, metrics and the optional cleanup service. Add a provider package,
such as `Leonix.OnceGuard.PostgreSql`.

**When not to use it:** side effects outside your database (payment APIs, emails) are not covered. Key storage must be in
the same database as the effects you want to protect.

Supports .NET 10. MIT licensed. Part of [Leonix](https://github.com/leonix-dev).

```csharp
builder.Services.AddOnceGuard(guard =>
{
    guard.UsePostgreSql(dataSource);
    guard.Options.DefaultRetention = TimeSpan.FromDays(7);
});

// Inside your consumer's transaction:
var claim = await guard.TryClaimAsync(transaction, new IdempotencyKey("billing.order-placed", messageId), ct);
if (claim.Status is ClaimStatus.Duplicate)
{
    return;
}

// ... business writes on the same transaction ...
await transaction.CommitAsync(ct);
```

Read the documentation for the retention formula and limitations: <https://github.com/leonix-dev/onceguard>.
