using Leonix.OnceGuard.Storage.Conformance;

namespace Leonix.OnceGuard.SqlServer.Tests;

/// <summary>Runs the shared leased execute-once contract against SQL Server.</summary>
public sealed class SqlServerLeaseConformanceTests : OnceGuardLeaseConformanceTests
{
    protected override async Task<OnceGuardTestContext> CreateContextAsync()
    {
        var connectionString = await SqlServerTestServer.GetConnectionStringAsync();
        if (connectionString is null)
        {
            Assert.Skip("No SQL Server available. Set ONCEGUARD_TEST_SQLSERVER or start Docker for Testcontainers.");
        }

        return await SqlServerTestContext.CreateAsync(connectionString!);
    }
}
