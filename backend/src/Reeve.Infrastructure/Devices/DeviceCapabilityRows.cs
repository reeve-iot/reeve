using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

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

    public static async Task<ILookup<Guid, DeviceCapabilityResponse>> ReadAsync(
        ReeveDbContext db, IReadOnlyCollection<Guid> logicalDeviceIds, CancellationToken cancellationToken)
    {
        var rows = await db.DeviceCapabilities.AsNoTracking()
            .Where(c => logicalDeviceIds.Contains(c.LogicalDeviceId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.ToLookup(
            c => c.LogicalDeviceId,
            c => new DeviceCapabilityResponse(c.CapabilityKey, c.FriendlyName ?? c.DisplayName, c.FriendlyName,
                c.IsControllable, c.Unit, DeviceProjection.ParseAllowedValues(c.AllowedValuesJson)));
    }

    public static async Task SyncAsync(ReeveDbContext db, DeviceIngestViewCache views, Guid logicalDeviceId, Guid reportingSourceId,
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
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var stored = await db.DeviceCapabilities.AsNoTracking()
            .Where(c => c.LogicalDeviceId == logicalDeviceId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var stale = stored.Where(c => !declared.Contains(c.CapabilityKey)).Select(c => c.Id).ToList();
        if (stale.Count > 0
            && await db.DeviceCapabilities.Where(c => stale.Contains(c.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) > 0)
            views.InvalidateAfterCommit(db, logicalDeviceId);

        var storedByKey = stored.ToDictionary(c => c.CapabilityKey, StringComparer.Ordinal);
        var changed = resolved
            .Where(definition => definition.Key.Length <= KeyMax)
            .Select(Bounded)
            .Where(definition => !storedByKey.TryGetValue(definition.Key, out var row) || !Holds(row, definition))
            .OrderBy(definition => definition.Key, StringComparer.Ordinal)
            .ToList();
        if (changed.Count > 0 && await UpsertAsync(db, logicalDeviceId, changed, cancellationToken).ConfigureAwait(false) > 0)
            views.InvalidateAfterCommit(db, logicalDeviceId);
    }

    internal static Task<int> UpsertAsync(ReeveDbContext db, Guid logicalDeviceId, List<DeviceCapabilityDefinition> changed, CancellationToken cancellationToken)
    {
        var ids = changed.Select(_ => Guid.NewGuid()).ToArray();
        var keys = changed.Select(c => c.Key).ToArray();
        var displayNames = changed.Select(c => c.DisplayName).ToArray();
        var controllable = changed.Select(c => c.IsControllable).ToArray();
        var units = changed.Select(c => c.Unit).ToArray();
        var allowedValues = changed.Select(c => c.AllowedValues is null ? null : JsonSerializer.Serialize(c.AllowedValues)).ToArray();
        return db.WritingAsync(ChangeSet.Of(new Change(ChangeKind.Device, logicalDeviceId)), () => db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_capabilities AS held
                ("Id", logical_device_id, "CapabilityKey", "DisplayName", "IsControllable", "Unit", "AllowedValuesJson")
            SELECT id, {logicalDeviceId}, key, display_name, controllable, unit, allowed_values::jsonb
            FROM unnest({ids}, {keys}, {displayNames}, {controllable}, {units}, {allowedValues})
                AS declared(id, key, display_name, controllable, unit, allowed_values)
            ON CONFLICT (logical_device_id, "CapabilityKey") DO UPDATE SET
                "DisplayName" = EXCLUDED."DisplayName",
                "IsControllable" = EXCLUDED."IsControllable",
                "Unit" = EXCLUDED."Unit",
                "AllowedValuesJson" = EXCLUDED."AllowedValuesJson"
            WHERE (held."DisplayName", held."IsControllable", held."Unit", held."AllowedValuesJson")
                IS DISTINCT FROM (EXCLUDED."DisplayName", EXCLUDED."IsControllable", EXCLUDED."Unit", EXCLUDED."AllowedValuesJson")
            """, cancellationToken));
    }

    private static DeviceCapabilityDefinition Bounded(DeviceCapabilityDefinition definition) => definition with
    {
        DisplayName = Bound(string.IsNullOrWhiteSpace(definition.DisplayName) ? definition.Key : definition.DisplayName, DisplayNameMax)!,
        Unit = Bound(definition.Unit, UnitMax),
    };

    private static bool Holds(DeviceCapability row, DeviceCapabilityDefinition definition) =>
        row.DisplayName == definition.DisplayName
        && row.IsControllable == definition.IsControllable
        && row.Unit == definition.Unit
        && SameValues(row.AllowedValuesJson, definition.AllowedValues);

    private static bool SameValues(string? storedJson, IReadOnlyCollection<string>? declared) =>
        storedJson is null || declared is null
            ? storedJson is null && declared is null
            : JsonSerializer.Deserialize<string[]>(storedJson)!.SequenceEqual(declared, StringComparer.Ordinal);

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

    public static async Task MoveAsync(
        ReeveDbContext db, DeviceIngestViewCache views, Guid fromId, Guid toId, CancellationToken cancellationToken)
    {
        var moved = await db.DeviceCapabilities
            .Where(c => c.LogicalDeviceId == fromId
                && !db.DeviceCapabilities.Any(t => t.LogicalDeviceId == toId && t.CapabilityKey == c.CapabilityKey))
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.LogicalDeviceId, toId), cancellationToken).ConfigureAwait(false);
        if (moved > 0)
        {
            views.InvalidateAfterCommit(db, fromId);
            views.InvalidateAfterCommit(db, toId);
        }

        if (await db.DeviceCapabilities.Where(c => c.LogicalDeviceId == fromId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false) > 0)
            views.InvalidateAfterCommit(db, fromId);
    }
}

internal sealed record DeviceCapabilityDefinition(
    string Key,
    string DisplayName,
    bool IsControllable,
    string? Unit,
    IReadOnlyCollection<string>? AllowedValues);

internal sealed record SourceCapabilities(Guid SourceId, int Priority, IReadOnlyCollection<DeviceCapabilityDefinition> Capabilities);
