using Microsoft.Extensions.Logging;

namespace Leonix.OnceGuard;

/// <summary>Source-generated log messages. Key values and fingerprints are never logged; only the scope and a hash prefix.</summary>
internal static partial class OnceGuardLog
{
    [LoggerMessage(EventId = 1001, Level = LogLevel.Debug, Message = "Claim evaluated: scope {Scope}, key hash {KeyHash}, status {Status}")]
    public static partial void ClaimEvaluated(ILogger logger, string scope, string keyHash, string status);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Debug, Message = "Purged {Deleted} expired keys")]
    public static partial void Purged(ILogger logger, int deleted);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Error, Message = "Purge of expired keys failed; the next scheduled purge will retry")]
    public static partial void PurgeFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 1004, Level = LogLevel.Debug, Message = "Lease evaluated: scope {Scope}, key hash {KeyHash}, status {Status}")]
    public static partial void LeaseEvaluated(ILogger logger, string scope, string keyHash, string status);
}
