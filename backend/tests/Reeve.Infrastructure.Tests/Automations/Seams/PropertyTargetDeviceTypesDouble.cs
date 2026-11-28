using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Tests.Automations.Seams;

internal sealed class PropertyTargetDeviceTypesDouble : IPropertyTargetDeviceTypes
{
    public Dictionary<Guid, DeviceType> Live { get; } = [];

    public List<IReadOnlyCollection<Guid>> Reads { get; } = [];

    public Guid Add(DeviceType type)
    {
        var id = Guid.NewGuid();
        Live[id] = type;
        return id;
    }

    public Task<IReadOnlyDictionary<Guid, DeviceType>> ReadLiveAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        Reads.Add([.. deviceIds]);
        return Task.FromResult<IReadOnlyDictionary<Guid, DeviceType>>(
            Live.Where(device => deviceIds.Contains(device.Key)).ToDictionary(device => device.Key, device => device.Value));
    }
}
