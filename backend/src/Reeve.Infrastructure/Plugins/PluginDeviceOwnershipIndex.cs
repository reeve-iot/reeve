using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginDeviceOwnershipIndex(
    IConfigView<DeviceState> devices, IEnumerable<IConfigSnapshot> snapshots, TimeProvider time) : IPluginDeviceOwnershipIndex
{
    private static readonly TimeSpan ReloadPause = TimeSpan.FromSeconds(5);

    private long nextReload;

    public bool TryGet(Guid pluginInstanceId, string externalId, out OwnedDevice owned)
    {
        if (devices.TryGet() is { } state
            && state.Ownership.Forward.TryGetValue(new SourceKey(pluginInstanceId, externalId.Trim()), out var source))
        {
            owned = source.ToOwned();
            return true;
        }

        owned = default;
        return false;
    }

    public bool TryGetByLogicalId(Guid logicalDeviceId, out OwnedDevice owned)
    {
        owned = default;
        if (devices.TryGet() is not { } state)
        {
            return false;
        }

        if (state.Ownership.ByLogical.TryGetValue(logicalDeviceId, out var sources))
        {
            owned = sources[0].ToOwned();
            return true;
        }

        if (!state.Devices.ContainsKey(logicalDeviceId))
        {
            AskForReload();
        }

        return false;
    }

    public bool TryGetSource(Guid logicalDeviceId, string externalId, out OwnedDevice owned)
    {
        owned = default;
        if (devices.TryGet() is not { } state)
        {
            return false;
        }

        if (state.Ownership.ByLogical.TryGetValue(logicalDeviceId, out var sources))
        {
            var sought = externalId.Trim();
            foreach (var source in sources)
            {
                if (string.Equals(source.ExternalId, sought, StringComparison.Ordinal))
                {
                    owned = source.ToOwned();
                    return true;
                }
            }
        }

        AskForReload();
        return false;
    }

    private void AskForReload()
    {
        var now = time.GetTimestamp();
        var next = Volatile.Read(ref nextReload);
        if (now >= next
            && Interlocked.CompareExchange(ref nextReload, now + (long)(ReloadPause.TotalSeconds * time.TimestampFrequency), next) == next)
        {
            _ = snapshots.SingleOrDefault(snapshot => snapshot.Group == ConfigGroup.Devices)?.ReloadAsync(CancellationToken.None);
        }
    }
}
