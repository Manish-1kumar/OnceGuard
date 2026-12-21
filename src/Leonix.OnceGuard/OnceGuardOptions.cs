namespace Leonix.OnceGuard;

/// <summary>Product-wide OnceGuard options. Set through <see cref="OnceGuardBuilder.Options"/>.</summary>
public sealed class OnceGuardOptions
{
    /// <summary>The shortest allowed retention: 1 minute.</summary>
    public static readonly TimeSpan MinRetention = TimeSpan.FromMinutes(1);

    /// <summary>The longest allowed retention: 3650 days.</summary>
    public static readonly TimeSpan MaxRetention = TimeSpan.FromDays(3650);

    /// <summary>The shortest allowed lease duration: 1 second.</summary>
    public static readonly TimeSpan MinLeaseDuration = TimeSpan.FromSeconds(1);

    /// <summary>The longest allowed lease duration: 1 hour.</summary>
    public static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a key is remembered after the claim commits. Default: 7 days. Must be between 1 minute and 3650 days.
    /// Retention is the exact deduplication window: a duplicate that arrives after it is processed again.
    /// </summary>
    public TimeSpan DefaultRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How long a lease in the leased execute-once mode is held before another caller can take it over. Default: 30
    /// seconds. Must be between 1 second and 1 hour.
    /// </summary>
    public TimeSpan DefaultLeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    internal void Validate()
    {
        ValidateRetention(DefaultRetention, nameof(DefaultRetention));
        ValidateLeaseDuration(DefaultLeaseDuration, nameof(DefaultLeaseDuration));
    }

    internal static void ValidateLeaseDuration(TimeSpan leaseDuration, string paramName)
    {
        if (leaseDuration < MinLeaseDuration || leaseDuration > MaxLeaseDuration)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                leaseDuration,
                $"Lease duration must be between {MinLeaseDuration} and {MaxLeaseDuration}.");
        }
    }

    internal static void ValidateRetention(TimeSpan retention, string paramName)
    {
        if (retention < MinRetention || retention > MaxRetention)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                retention,
                $"Retention must be between {MinRetention} and {MaxRetention}.");
        }
    }
}

/// <summary>Options for the optional cleanup hosted service, registered through <c>AddOnceGuardCleanup</c>.</summary>
public sealed class OnceGuardCleanupOptions
{
    /// <summary>How often expired keys are purged. Default: every 10 minutes. Must be between 1 second and 24 hours.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The maximum number of rows deleted per purge. Default: 1000. Must be between 1 and 100,000.</summary>
    public int BatchSize { get; set; } = 1000;

    internal void Validate()
    {
        if (Interval < TimeSpan.FromSeconds(1) || Interval > TimeSpan.FromHours(24))
        {
            throw new ArgumentOutOfRangeException(
                nameof(Interval),
                Interval,
                "Interval must be between 1 second and 24 hours.");
        }

        if (BatchSize < 1 || BatchSize > 100_000)
        {
            throw new ArgumentOutOfRangeException(
                nameof(BatchSize),
                BatchSize,
                "BatchSize must be between 1 and 100,000.");
        }
    }
}
