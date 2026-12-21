using System.Diagnostics.Metrics;
using System.Reflection;

namespace Leonix.OnceGuard;

/// <summary>Metrics for OnceGuard. The meter is <c>Leonix.OnceGuard</c>.</summary>
internal static class OnceGuardMetrics
{
    private static readonly Assembly ThisAssembly = typeof(OnceGuardMetrics).Assembly;

    private static readonly Meter MeterInstance = new(
        "Leonix.OnceGuard",
        ThisAssembly.GetName().Version?.ToString(3) ?? "0.0.0");

    /// <summary>Count of claim attempts, tagged by <c>status</c> and <c>scope</c>.</summary>
    public static readonly Counter<long> Claims = MeterInstance.CreateCounter<long>(
        "onceguard.claims",
        "{claim}",
        "Count of claim attempts, tagged by status and scope.");

    /// <summary>Count of expired keys deleted.</summary>
    public static readonly Counter<long> Purged = MeterInstance.CreateCounter<long>(
        "onceguard.purged",
        "{key}",
        "Count of expired keys deleted.");

    /// <summary>Count of lease operations, tagged by <c>status</c> and <c>scope</c>.</summary>
    public static readonly Counter<long> Leases = MeterInstance.CreateCounter<long>(
        "onceguard.leases",
        "{operation}",
        "Count of lease acquisitions, completions and releases, tagged by status and scope.");
}
