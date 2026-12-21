using Leonix.OnceGuard.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard;

/// <summary>Registers OnceGuard services.</summary>
public static class OnceGuardServiceCollectionExtensions
{
    /// <summary>
    /// Registers OnceGuard. Configure exactly one provider inside <paramref name="configure"/>, for example
    /// <c>guard.UsePostgreSql(dataSource)</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the provider and the options.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddOnceGuard(this IServiceCollection services, Action<OnceGuardBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new OnceGuardBuilder(services);
        configure(builder);
        builder.Options.Validate();

        services.AddSingleton(builder.Options);
        services.TryAddSingleton(sp => new GuardService(
            sp.GetRequiredService<IOnceGuardStore>(),
            sp.GetRequiredService<OnceGuardOptions>(),
            sp.GetRequiredService<ILogger<GuardService>>()));
        services.TryAddSingleton<IOnceGuard>(sp => sp.GetRequiredService<GuardService>());
        services.TryAddSingleton<IOnceGuardMaintenance>(sp => sp.GetRequiredService<GuardService>());
        services.TryAddSingleton<IOnceGuardSchemaManager>(sp =>
            sp.GetRequiredService<IOnceGuardStore>() as IOnceGuardSchemaManager
            ?? throw new InvalidOperationException("The configured OnceGuard store does not implement IOnceGuardSchemaManager."));
        services.TryAddSingleton<IOnceGuardLeases>(sp =>
            sp.GetRequiredService<IOnceGuardStore>() is IOnceGuardLeaseStore leaseStore
                ? new LeaseService(
                    leaseStore,
                    sp.GetRequiredService<OnceGuardOptions>(),
                    sp.GetRequiredService<ILogger<LeaseService>>())
                : throw new InvalidOperationException("The configured OnceGuard store does not implement IOnceGuardLeaseStore."));

        return services;
    }

    /// <summary>
    /// Registers the optional cleanup hosted service. It purges expired keys on an interval with
    /// <see cref="IOnceGuardMaintenance.PurgeExpiredAsync"/>. Call <see cref="AddOnceGuard"/> first.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional cleanup settings.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddOnceGuardCleanup(
        this IServiceCollection services,
        Action<OnceGuardCleanupOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (!services.Any(d => d.ServiceType == typeof(OnceGuardOptions)))
        {
            throw new InvalidOperationException("Call AddOnceGuard before AddOnceGuardCleanup.");
        }

        var options = new OnceGuardCleanupOptions();
        configure?.Invoke(options);
        options.Validate();

        services.AddSingleton(options);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OnceGuardCleanupService>());
        return services;
    }
}
