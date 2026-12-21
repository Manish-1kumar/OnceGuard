using Leonix.OnceGuard.Storage.Conformance;

namespace Leonix.OnceGuard.PostgreSql.Tests;

/// <summary>Runs the shared conformance suite against PostgreSQL.</summary>
public sealed class PostgreSqlConformanceTests : OnceGuardConformanceTests
{
    protected override async Task<OnceGuardTestContext> CreateContextAsync()
    {
        var dataSource = await PostgreSqlTestServer.GetDataSourceAsync();
        if (dataSource is null)
        {
            Assert.Skip("No PostgreSQL server available. Set ONCEGUARD_TEST_POSTGRES or start Docker for Testcontainers.");
        }

        return await PostgreSqlTestContext.CreateAsync(dataSource);
    }
}
