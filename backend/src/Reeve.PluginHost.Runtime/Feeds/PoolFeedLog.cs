using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Feeds;

internal static partial class PoolFeedLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Feed} feed handler of the instance {InstanceId} did not finish a snapshot within {Deadline}; its token was cancelled and the snapshot of device {LogicalDeviceId:N} was dropped.")]
    public static partial void DeadlineExceeded(ILogger logger, string feed, Guid instanceId, TimeSpan deadline, Guid logicalDeviceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A {Feed} feed delivery to the instance {InstanceId} could not be read and was dropped.")]
    public static partial void Malformed(ILogger logger, Exception exception, string feed, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A {Feed} feed handler of the instance {InstanceId} failed after its deadline.")]
    public static partial void FailedAfterDeadline(ILogger logger, Exception exception, string feed, Guid instanceId);
}
