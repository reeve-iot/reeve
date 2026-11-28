namespace Reeve.Infrastructure.Plugins;

public readonly record struct OwnedDevice(Guid PluginInstanceId, Guid LogicalDeviceId, string DeviceType);

public interface IPluginDeviceOwnershipIndex
{
    bool TryGet(Guid pluginInstanceId, string externalId, out OwnedDevice owned);

    bool TryGetByLogicalId(Guid logicalDeviceId, out OwnedDevice owned);

    bool TryGetSource(Guid logicalDeviceId, string externalId, out OwnedDevice owned);

    void Upsert(string externalId, OwnedDevice owned);

    void Remove(Guid pluginInstanceId, string externalId);
}
