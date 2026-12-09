using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices;

internal static class DeviceCapabilityRows
{
    private const int KeyMax = 100, DisplayNameMax = 200, UnitMax = 32;

    internal static IEnumerable<DeviceCapabilityDefinition> FromDescriptor(CapabilityAvailabilityDescriptor? descriptor)
    {
        if (descriptor is null) yield break;
        foreach (var capability in descriptor.Capabilities)
        {
            var allowedValues = capability.Kind is CapabilityKind.Enum or CapabilityKind.OpenEnum or CapabilityKind.TokenSet
                ? capability.AllowedTokens
                : null;
            yield return new DeviceCapabilityDefinition(capability.Key, capability.Label, capability.Controllable, capability.Unit, allowedValues);
        }
    }

    public static async Task SyncAsync(ReeveDbContext db, Guid logicalDeviceId, Guid reportingSourceId,
        IReadOnlyCollection<DeviceCapabilityDefinition> capabilities, CancellationToken cancellationToken)
    {
        var reportingPriority = await db.DeviceSources.AsNoTracking()
            .Where(source => source.Id == reportingSourceId).Select(source => source.Priority)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        var others = await db.DeviceCurrentStates.AsNoTracking()
            .Where(state => state.DeviceSourceId != reportingSourceId)
            .Join(db.DeviceSources.Where(source => EF.Property<Guid?>(source, "LogicalDeviceId") == logicalDeviceId),
                state => state.DeviceSourceId, source => source.Id,
                (state, source) => new { source.Id, source.Priority, state.CapabilityDescriptorJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var sources = new List<SourceCapabilities> { new(reportingSourceId, reportingPriority, capabilities) };
        sources.AddRange(others.Select(other => new SourceCapabilities(other.Id, other.Priority,
            FromDescriptor(DeviceProjection.DeserializeAvailabilityDescriptor(other.CapabilityDescriptorJson)).ToList())));
        var resolved = Resolve(sources);
        var declared = resolved.Select(c => c.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = (await db.DeviceCapabilities.Where(c => c.LogicalDeviceId == logicalDeviceId).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Where(c => !declared.Contains(c.CapabilityKey)).ToList();
        db.DeviceCapabilities.RemoveRange(stale);

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        foreach (var definition in resolved)
        {
            if (definition.Key.Length > KeyMax) continue;
            var capability = definition with
            {
                DisplayName = Bound(string.IsNullOrWhiteSpace(definition.DisplayName) ? definition.Key : definition.DisplayName, DisplayNameMax)!,
                Unit = Bound(definition.Unit, UnitMax),
            };
            var allowedValuesJson = capability.AllowedValues != null ? JsonSerializer.Serialize(capability.AllowedValues) : null;
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO core.device_capabilities
                    ("Id", logical_device_id, "CapabilityKey", "DisplayName", "IsControllable", "Unit", "AllowedValuesJson")
                VALUES ({Guid.NewGuid()}, {logicalDeviceId}, {capability.Key}, {capability.DisplayName}, {capability.IsControllable}, {capability.Unit}, {allowedValuesJson}::jsonb)
                ON CONFLICT (logical_device_id, "CapabilityKey") DO UPDATE SET
                    "DisplayName" = EXCLUDED."DisplayName",
                    "IsControllable" = EXCLUDED."IsControllable",
                    "Unit" = EXCLUDED."Unit",
                    "AllowedValuesJson" = EXCLUDED."AllowedValuesJson"
                """, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<DeviceCapabilityDefinition> Resolve(IEnumerable<SourceCapabilities> sources)
    {
        var ordered = sources.OrderBy(source => source.Priority).ThenBy(source => source.SourceId).ToList();
        var byKey = new Dictionary<string, DeviceCapabilityDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in ordered)
        {
            foreach (var definition in source.Capabilities)
            {
                byKey[definition.Key] = byKey.TryGetValue(definition.Key, out var winner)
                    ? winner with { IsControllable = winner.IsControllable || definition.IsControllable }
                    : definition;
            }
        }
        return [.. byKey.Values];
    }

    private static string? Bound(string? value, int max) => value is { } text && text.Length > max ? text[..max] : value;

    public static async Task MoveAsync(ReeveDbContext db, Guid fromId, Guid toId, CancellationToken cancellationToken)
    {
        await db.DeviceCapabilities
            .Where(c => c.LogicalDeviceId == fromId
                && !db.DeviceCapabilities.Any(t => t.LogicalDeviceId == toId && t.CapabilityKey == c.CapabilityKey))
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.LogicalDeviceId, toId), cancellationToken).ConfigureAwait(false);
        await db.DeviceCapabilities.Where(c => c.LogicalDeviceId == fromId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

internal sealed record DeviceCapabilityDefinition(
    string Key,
    string DisplayName,
    bool IsControllable,
    string? Unit,
    IReadOnlyCollection<string>? AllowedValues);

internal sealed record SourceCapabilities(Guid SourceId, int Priority, IReadOnlyCollection<DeviceCapabilityDefinition> Capabilities);
