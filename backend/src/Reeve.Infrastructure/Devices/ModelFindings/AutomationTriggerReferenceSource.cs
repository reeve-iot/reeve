using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class AutomationTriggerReferenceSource(ReeveDbContext db) : IDeviceReferenceSource
{
    private const string AutomationObjectType = "automation";

    public string ObjectType => AutomationObjectType;

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var probe = System.Text.Json.JsonSerializer.Serialize(new { deviceId });
        var triggers = await db.AutomationTriggers.AsNoTracking()
            .Where(trigger => EF.Functions.JsonContains(trigger.ConfigurationJson, probe))
            .ToListAsync(cancellationToken);
        return Read(triggers.Where(trigger => TriggerDeviceReference.Read(trigger) == deviceId), deviceId);
    }

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Guid>>([]);

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        var triggers = await db.AutomationTriggers.AsNoTracking().Where(trigger => objectIds.Contains(trigger.AutomationId))
            .ToListAsync(cancellationToken);
        return Read(triggers, null);
    }

    internal static IReadOnlyList<DeviceReference> Read(IEnumerable<Reeve.Domain.Entities.AutomationTrigger> triggers, Guid? expectedDevice)
    {
        var references = new List<DeviceReference>();
        foreach (var trigger in triggers)
        {
            var parsed = TriggerReferenceConfigReader.Read(trigger.ConfigurationJson);
            if (parsed.DeviceId is not { } deviceId || (expectedDevice.HasValue && expectedDevice != deviceId)) continue;
            AddTriggerReferences(references, trigger, parsed, deviceId);
        }
        return references;
    }

    private static void AddTriggerReferences(List<DeviceReference> references, Reeve.Domain.Entities.AutomationTrigger trigger,
        TriggerReferenceConfig parsed, Guid deviceId)
    {
        var before = references.Count;
        var isStateChange = trigger.TriggerTypeId.Equals("StateChange", StringComparison.OrdinalIgnoreCase);
        if (parsed.CapabilityKey is { Length: > 0 } key)
            references.Add(new(AutomationObjectType, trigger.AutomationId, DeviceModelReference.Bound($"trigger:{trigger.Id}:{key}"), deviceId, key, null, null,
                DeviceReferenceKind.StateRead,
                StoredText: isStateChange ? parsed.ToValue : null, ComparisonOperator: isStateChange ? parsed.Operator : null));
        if (isStateChange && parsed.CapabilityKey is { Length: > 0 } fromKey && parsed.FromValue is { Length: > 0 } from)
            references.Add(new(AutomationObjectType, trigger.AutomationId, DeviceModelReference.Bound($"trigger:{trigger.Id}:{fromKey}:from"), deviceId, fromKey,
                null, null, DeviceReferenceKind.StateRead, StoredText: from));
        if (trigger.TriggerTypeId.Equals("DeviceEvent", StringComparison.OrdinalIgnoreCase) && parsed.ButtonIndex is { } button)
            references.Add(new(AutomationObjectType, trigger.AutomationId, DeviceModelReference.Bound($"trigger:{trigger.Id}:buttonIndex:{button}"), deviceId,
                null, null, button, DeviceReferenceKind.ButtonEvent));
        if (references.Count == before)
            references.Add(new(AutomationObjectType, trigger.AutomationId, DeviceModelReference.Bound($"trigger:{trigger.Id}:device"), deviceId, null, null, null,
                DeviceReferenceKind.Device));
    }
}
