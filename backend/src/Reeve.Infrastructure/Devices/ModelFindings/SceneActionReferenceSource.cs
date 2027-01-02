using Reeve.Application.Devices.Canonical;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class SceneActionReferenceSource(ReeveDbContext db) : IDeviceReferenceSource
{
    public string ObjectType => "scene";

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var actions = await db.SceneDeviceActions.AsNoTracking().Where(action => action.LogicalDeviceId == deviceId)
            .ToListAsync(cancellationToken);
        return await ToReferencesAsync(actions, cancellationToken);
    }

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        var actions = await db.SceneDeviceActions.AsNoTracking().Where(action => objectIds.Contains(action.SceneId))
            .ToListAsync(cancellationToken);
        return await ToReferencesAsync(actions, cancellationToken);
    }

    private async Task<IReadOnlyList<DeviceReference>> ToReferencesAsync(IReadOnlyList<SceneDeviceAction> actions, CancellationToken cancellationToken)
    {
        var deviceIds = actions.Select(action => action.LogicalDeviceId).Distinct().ToArray();
        var deviceTypes = await db.LogicalDevices.AsNoTracking().Where(device => deviceIds.Contains(device.Id))
            .ToDictionaryAsync(device => device.Id, device => device.DeviceType, cancellationToken);
        return Canonical(actions, deviceTypes);
    }

    internal static IReadOnlyList<DeviceReference> Canonical(
        IEnumerable<SceneDeviceAction> actions, IReadOnlyDictionary<Guid, string> deviceTypes) =>
        actions.Select(action => deviceTypes.TryGetValue(action.LogicalDeviceId, out var type) && IsCanonicalKey(type, action.CapabilityKey)
                ? new DeviceReference("scene", action.SceneId, $"action:{action.Id}:{action.CapabilityKey}",
                    action.LogicalDeviceId, action.CapabilityKey, null, null, DeviceReferenceKind.Write, StoredValueOf(action))
                : new DeviceReference("scene", action.SceneId, $"action:{action.Id}:{action.CapabilityKey}",
                    action.LogicalDeviceId, null, null, null, DeviceReferenceKind.Device))
            .ToArray();

    private static DeviceCommandValue? StoredValueOf(SceneDeviceAction action)
    {
        try { return JsonSerializer.Deserialize<DeviceCommandValue>(action.TargetValueJson, CapabilityDescriptorSerialization.Options); }
        catch (JsonException) { return null; }
    }

    internal static bool IsCanonicalKey(string deviceType, string key)
    {
        if (!Enum.TryParse<DeviceType>(deviceType, ignoreCase: true, out var type)
            || !CanonicalCapabilityCatalog.All.TryGetValue(type, out var catalog)) return false;
        var catalogKey = ChannelMemberKeys.TryParse(key, out var path, out _, out _) ? $"{path}.channels" : key;
        return catalog.Any(entry => string.Equals(entry.Key, catalogKey, StringComparison.OrdinalIgnoreCase));
    }
}
