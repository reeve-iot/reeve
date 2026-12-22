namespace Reeve.Infrastructure.Alerts.Delivery;

public sealed class SinkNotRunningException(Guid sinkInstanceId)
    : InvalidOperationException($"Notification sink {sinkInstanceId} is not running on the replica that tried to send.");
