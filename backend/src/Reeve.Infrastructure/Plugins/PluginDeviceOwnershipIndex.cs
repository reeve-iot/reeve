using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginDeviceOwnershipIndex(IConfigView<DeviceState> devices) : IPluginDeviceOwnershipIndex
{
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

        return false;
    }
}
