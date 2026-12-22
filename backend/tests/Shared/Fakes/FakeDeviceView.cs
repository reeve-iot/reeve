using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Tests.Shared;

internal sealed class FakeDeviceView : IConfigView<DeviceState>
{
    private readonly List<DeviceRow> rows = [];
    private volatile DeviceState? current = DeviceState.Load([]);

    public FakeDeviceView() => Index = new PluginDeviceOwnershipIndex(this, [], TimeProvider.System);

    public event Action? Changed;

    public PluginDeviceOwnershipIndex Index { get; }

    public DeviceState? TryGet() => current;

    public void Set(DeviceState? next)
    {
        current = next;
        Changed?.Invoke();
    }

    public void Own(string externalId, OwnedDevice owned)
    {
        var device = rows.Find(row => row.Id == owned.LogicalDeviceId);
        if (device is null)
        {
            device = new DeviceRow(owned.LogicalDeviceId, "device", owned.DeviceType, null, []);
            rows.Add(device);
        }

        device.Sources.Add(new SourceRow(Guid.NewGuid(), owned.PluginInstanceId, externalId, device.Sources.Count, owned.DeviceType));
        Set(DeviceState.Load(rows, current));
    }
}
