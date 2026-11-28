namespace Reeve.Infrastructure.Plugins;

internal interface ISourceTimedDeviceStateSink
{
    Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, DateTimeOffset? sourceObservedAtUtc, CancellationToken cancellationToken);
}
