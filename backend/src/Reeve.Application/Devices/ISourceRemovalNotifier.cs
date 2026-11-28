namespace Reeve.Application.Devices;

public readonly record struct RemovedDeviceSource(Guid PluginInstanceId, string ExternalId);

public interface ISourceRemovalNotifier
{
    void Notify(IReadOnlyCollection<RemovedDeviceSource> removed, Guid? actorUserId);

    Task<string?> DescribeAsync(RemovedDeviceSource source, CancellationToken cancellationToken);
}
