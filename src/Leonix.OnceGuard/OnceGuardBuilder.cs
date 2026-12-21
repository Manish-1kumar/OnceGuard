using Microsoft.Extensions.DependencyInjection;

namespace Leonix.OnceGuard;

/// <summary>Configures OnceGuard registration. Passed to <see cref="OnceGuardServiceCollectionExtensions.AddOnceGuard"/>.</summary>
/// <remarks>Not thread-safe. Use it only inside the <c>AddOnceGuard</c> callback.</remarks>
public sealed class OnceGuardBuilder
{
    internal OnceGuardBuilder(IServiceCollection services)
    {
        Services = services;
        Options = new OnceGuardOptions();
    }

    /// <summary>The service collection. Provider extensions register their store here.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Product-wide options. Changes after <c>AddOnceGuard</c> returns are not picked up.</summary>
    public OnceGuardOptions Options { get; }
}
