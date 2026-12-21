using Leonix.OnceGuard.Storage.Conformance;

namespace Leonix.OnceGuard.PostgreSql.Tests;

/// <summary>Runs the shared leased execute-once contract against PostgreSQL.</summary>
public sealed class PostgreSqlLeaseConformanceTests : OnceGuardLeaseConformanceTests
{
    protected override async Task<OnceGuardTestContext> CreateContextAsync()
    {
        var dataSource = await PostgreSqlTestServer.GetDataSourceAsync();
        if (dataSource is null)
        {
            Assert.Skip("No PostgreSQL server available. Set ONCEGUARD_TEST_POSTGRES or start Docker for Testcontainers.");
        }

        return await PostgreSqlTestContext.CreateAsync(dataSource!);
    }
}
