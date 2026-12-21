using System.Data.Common;
using Leonix.OnceGuard;
using Leonix.OnceGuard.PostgreSql;
using Leonix.OnceGuard.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

// Crash worker for test T15. It is not a test: it claims a key, writes a business row, prints READY and waits to be
// killed before the transaction commits. Usage: <provider> <connectionString> <schema> <scope> <keyValue>
if (args.Length != 5)
{
    Console.Error.WriteLine("Usage: <postgres|sqlserver> <connectionString> <schema> <scope> <keyValue>");
    return 2;
}

var providerName = args[0];
var connectionString = args[1];
var schema = args[2];
var key = new IdempotencyKey(args[3], args[4]);

var services = new ServiceCollection();
services.AddLogging();
if (providerName == "postgres")
{
    services.AddOnceGuard(guard => guard.UsePostgreSql(
        NpgsqlDataSource.Create(connectionString),
        pg => pg.Schema = schema));
}
else if (providerName == "sqlserver")
{
    services.AddOnceGuard(guard => guard.UseSqlServer(connectionString, sql => sql.Schema = schema));
}
else
{
    Console.Error.WriteLine($"Unknown provider '{providerName}'.");
    return 2;
}

await using var provider = services.BuildServiceProvider();
var guard = provider.GetRequiredService<IOnceGuard>();

DbConnection connection = providerName == "postgres"
    ? new NpgsqlConnection(connectionString)
    : new SqlConnection(connectionString);
await using (connection)
{
    await connection.OpenAsync().ConfigureAwait(false);
    await using var transaction = await connection.BeginTransactionAsync().ConfigureAwait(false);

    var claim = await guard.TryClaimAsync(transaction, key).ConfigureAwait(false);
    if (claim.Status != ClaimStatus.Claimed)
    {
        Console.WriteLine($"NOTCLAIMED {claim.Status}");
        return 1;
    }

    await using (var insert = connection.CreateCommand())
    {
        insert.Transaction = transaction;
        insert.CommandText = providerName == "postgres"
            ? $"INSERT INTO \"{schema}\".\"business_rows\" (key_index) VALUES (777001);"
            : $"INSERT INTO [{schema}].[business_rows] (key_index) VALUES (777001);";
        await insert.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    // The transaction stays open until the parent kills this process. Nothing must commit.
    Console.WriteLine("READY");
    Console.Out.Flush();
    await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
    return 0;
}
