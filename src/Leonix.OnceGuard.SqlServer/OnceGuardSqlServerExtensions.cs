using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Leonix.OnceGuard.SqlServer;

/// <summary>Registers the SQL Server provider for OnceGuard.</summary>
public static class OnceGuardSqlServerExtensions
{
    /// <summary>
    /// Configures OnceGuard to use SQL Server through <paramref name="connectionString"/>. Claims use the caller's
    /// connection and transaction; purge and schema commands open their own connection.
    /// </summary>
    /// <param name="builder">The OnceGuard builder.</param>
    /// <param name="connectionString">The SQL Server connection string. It is never logged.</param>
    /// <param name="configure">Optional provider settings.</param>
    /// <returns>The same builder.</returns>
    public static OnceGuardBuilder UseSqlServer(
        this OnceGuardBuilder builder,
        string connectionString,
        Action<OnceGuardSqlServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var options = new OnceGuardSqlServerOptions();
        configure?.Invoke(options);
        options.Validate();

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new SqlServerOnceGuardStore(connectionString, options));
        builder.Services.AddSingleton<IOnceGuardStore>(sp => sp.GetRequiredService<SqlServerOnceGuardStore>());
        builder.Services.AddSingleton<IOnceGuardLeaseStore>(sp => sp.GetRequiredService<SqlServerOnceGuardStore>());
        builder.Services.AddSingleton<IOnceGuardSchemaManager>(sp => sp.GetRequiredService<SqlServerOnceGuardStore>());
        return builder;
    }
}
