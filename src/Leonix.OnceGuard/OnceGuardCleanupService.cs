using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard;

/// <summary>Optional background cleanup. Registered only through <c>AddOnceGuardCleanup</c>.</summary>
internal sealed class OnceGuardCleanupService : BackgroundService
{
    private readonly IOnceGuardMaintenance _maintenance;
    private readonly OnceGuardCleanupOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    public OnceGuardCleanupService(
        IOnceGuardMaintenance maintenance,
        OnceGuardCleanupOptions options,
        ILogger<OnceGuardCleanupService> logger,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(maintenance);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _maintenance = maintenance;
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.Interval, _timeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _maintenance.PurgeExpiredAsync(_options.BatchSize, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Loop boundary: log and keep the cleanup loop alive. Database errors are retried on the next tick.
                OnceGuardLog.PurgeFailed(_logger, ex);
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
