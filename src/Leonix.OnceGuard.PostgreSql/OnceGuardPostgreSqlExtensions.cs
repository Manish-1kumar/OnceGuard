using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Leonix.OnceGuard.PostgreSql;

/// <summary>Registers the PostgreSQL provider for OnceGuard.</summary>
public static class OnceGuardPostgreSqlExtensions
{
    /// <summary>
    /// Configures OnceGuard to use PostgreSQL through <paramref name="dataSource"/>.
    /// </summary>
    /// <param name="builder">The OnceGuard builder.</param>
    /// <param name="dataSource">The Npgsql data source. Claims use the caller's connection and transaction.</param>
    /// <param name="configure">Optional provider settings.</param>
    /// <returns>The same builder.</returns>
    public static OnceGuardBuilder UsePostgreSql(
        this OnceGuardBuilder builder,
        NpgsqlDataSource dataSource,
        Action<OnceGuardPostgreSqlOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(dataSource);

        var options = new OnceGuardPostgreSqlOptions();
        configure?.Invoke(options);
        options.Validate();

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(sp => new NpgsqlOnceGuardStore(dataSource, options));
        builder.Services.AddSingleton<IOnceGuardStore>(sp => sp.GetRequiredService<NpgsqlOnceGuardStore>());
        builder.Services.AddSingleton<IOnceGuardLeaseStore>(sp => sp.GetRequiredService<NpgsqlOnceGuardStore>());
        builder.Services.AddSingleton<IOnceGuardSchemaManager>(sp => sp.GetRequiredService<NpgsqlOnceGuardStore>());
        return builder;
    }
}
