using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DeviceIngestViewFollower(Func<DeviceIngestViewCache> cache) : IReplicaChangeFollower
{
    public IReadOnlySet<ChangeKind> Kinds { get; } =
        new HashSet<ChangeKind>
        {
            ChangeKind.Device, ChangeKind.DeviceHealth, ChangeKind.DeviceSource, ChangeKind.DeviceFinding,
        };

    public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
    {
        if (changes.Any(change => change is { Id: null, Removed: false }))
        {
            cache().EvictAll();
            return Task.CompletedTask;
        }

        var devices = new List<Guid>();
        var sources = new List<Guid>();
        foreach (var change in changes)
        {
            if (change.Id is { } id)
            {
                (change.Kind == ChangeKind.DeviceSource ? sources : devices).Add(id);
            }
        }

        if (devices.Count > 0 || sources.Count > 0)
        {
            cache().Evict(devices, sources);
        }

        return Task.CompletedTask;
    }

    public Task ReconcileAsync(CancellationToken ct)
    {
        cache().EvictAll();
        return Task.CompletedTask;
    }
}
