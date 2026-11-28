namespace Reeve.Infrastructure.Plugins;

internal interface IContributedDeviceEventSink
{
    Task ContributeEventOntoDeviceAsync(
        Guid logicalDeviceId,
        Reeve.Contracts.DeviceEventOccurredEvent @event,
        DateTimeOffset? observedAtUtc,
        CancellationToken cancellationToken);
}
