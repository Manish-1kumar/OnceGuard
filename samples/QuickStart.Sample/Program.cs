// Quick start for OnceGuard. This is the source for the getting-started snippet.
// Run: set ONCEGUARD_SAMPLE_CONNECTION to a PostgreSQL connection string, then: dotnet run --project samples/QuickStart.Sample
using Leonix.OnceGuard;
using Leonix.OnceGuard.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

var connectionString = Environment.GetEnvironmentVariable("ONCEGUARD_SAMPLE_CONNECTION")
    ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=onceguard_sample";

var dataSource = NpgsqlDataSource.Create(connectionString);
var services = new ServiceCollection();
services.AddOnceGuard(guard =>
{
    guard.UsePostgreSql(dataSource);      // schema "onceguard", table "processed_keys"
    guard.Options.DefaultRetention = TimeSpan.FromDays(7);
});
await using var provider = services.BuildServiceProvider();

// 1. Create the schema once at startup. It is idempotent and only adds objects.
var schema = provider.GetRequiredService<IOnceGuardSchemaManager>();
await schema.EnsureCreatedAsync();

// 2. A consumer receives the same message twice. Only the first delivery does the work.
var guard = provider.GetRequiredService<IOnceGuard>();
var messageId = Guid.NewGuid().ToString("N");
var message = new OrderPlaced(messageId, "SKU-1", 2);

var first = await ProcessAsync(message, forceFailure: true);
Console.WriteLine($"Delivery 1 (rolled back): {first}");

var second = await ProcessAsync(message, forceFailure: false);
Console.WriteLine($"Delivery 2: {second}");

var duplicate = await ProcessAsync(message, forceFailure: false);
Console.WriteLine($"Delivery 3 (duplicate): {duplicate}");

async Task<ClaimStatus> ProcessAsync(OrderPlaced order, bool forceFailure)
{
    await using var connection = await dataSource.OpenConnectionAsync();
    await using var transaction = await connection.BeginTransactionAsync();

    // Claim first, inside the caller's transaction.
    var claim = await guard.TryClaimAsync(transaction, new IdempotencyKey("quickstart.order-placed", order.Id));
    if (claim.Status != ClaimStatus.Claimed)
    {
        await transaction.RollbackAsync();
        return claim.Status;
    }

    await using (var insert = connection.CreateCommand())
    {
        insert.Transaction = transaction;
        insert.CommandText = "CREATE TABLE IF NOT EXISTS onceguard_sample.orders (id text PRIMARY KEY, sku text NOT NULL, quantity int NOT NULL)";
        await insert.ExecuteNonQueryAsync();
    }

    await using (var insert = connection.CreateCommand())
    {
        insert.Transaction = transaction;
        insert.CommandText = "INSERT INTO onceguard_sample.orders (id, sku, quantity) VALUES (@id, @sku, @quantity)";
        insert.Parameters.AddWithValue("id", order.Id);
        insert.Parameters.AddWithValue("sku", order.Sku);
        insert.Parameters.AddWithValue("quantity", order.Quantity);
        await insert.ExecuteNonQueryAsync();
    }

    if (forceFailure)
    {
        // Simulates a crash or error before commit: the claim and the order row roll back together.
        await transaction.RollbackAsync();
        return ClaimStatus.Claimed;
    }

    // The key and the order row commit together.
    await transaction.CommitAsync();
    return claim.Status;
}

internal sealed record OrderPlaced(string Id, string Sku, int Quantity);
