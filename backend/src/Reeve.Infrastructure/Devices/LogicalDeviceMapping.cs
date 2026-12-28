using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Grains;

namespace Reeve.Infrastructure.Devices;

internal static class LogicalDeviceMapping
{
    public static LogicalDeviceDto ToDto(this LogicalDevice aggregate, DateTimeOffset now,
        AutomationFreshnessOptions freshness,
        UnwrittenDeviceStates unwritten,
        IReadOnlyDictionary<Guid, (string TypeId, string Name)>? pluginsById = null)
    {
        return new LogicalDeviceDto(
            aggregate.Id,
            aggregate.DeviceType,
            aggregate.FriendlyName,
            aggregate.RoomId,
            (Reeve.Contracts.Devices.FailoverPolicy)aggregate.FailoverPolicy,
            aggregate.ActiveSourceId,
            aggregate.Sources.OrderBy(s => s.Priority).Select(s => s.ToDto(now, freshness, aggregate.Id, unwritten, aggregate.FreshnessTtlSecondsOverride, pluginsById)).ToList(),
            aggregate.UpdatedAtUtc
        )
        {
            RetiredAtUtc = aggregate.RetiredAtUtc,
            BasicTilePreferences = DeviceService.MapBasicTilePreferences(aggregate.BasicTilePreferences),
            ExcludeFromAverageTemperature = aggregate.ExcludeFromAverageTemperature,
        };
    }

    public static DeviceSourceDto ToDto(this DeviceSource source, DateTimeOffset now,
        AutomationFreshnessOptions freshness,
        Guid logicalDeviceId,
        UnwrittenDeviceStates unwritten,
        int? freshnessTtlOverride,
        IReadOnlyDictionary<Guid, (string TypeId, string Name)>? pluginsById = null)
    {
        string? pluginTypeId = null, pluginDisplayName = null;
        if (pluginsById is not null && pluginsById.TryGetValue(source.PluginInstanceId, out var pa))
        {
            pluginTypeId = pa.TypeId;
            pluginDisplayName = pa.Name;
        }
        var staleTtl = DeviceFreshnessLabel.ResolveTtl(source.DeviceType, freshness, freshnessTtlOverride);
        var lastHeardAtUtc = source.CurrentState?.LastSeenAtUtc ?? source.LastSeenAtUtc;
        if (unwritten.TryGet(source.Id, logicalDeviceId, out var row) && row.CapturedAtUtc > lastHeardAtUtc)
        {
            lastHeardAtUtc = row.CapturedAtUtc;
        }

        var presentedHealth = SourceHealthPresentation.Compute(source.Health, lastHeardAtUtc, now, staleTtl);
        return new DeviceSourceDto(
            source.Id,
            source.PluginInstanceId,
            pluginTypeId,
            pluginDisplayName,
            source.ExternalId,
            source.DeviceType,
            source.FirmwareVersion,
            (Reeve.Contracts.Devices.SourceHealth)presentedHealth,
            lastHeardAtUtc,
            source.Priority,
            source.Capabilities.Select(c => new Reeve.Contracts.Devices.DeviceCapabilityDto(c.CapabilityKey, c.DisplayName, c.IsControllable)).ToList(),
            lastHeardAtUtc
        )
        {
            ReportedName = source.ReportedName,
            FriendlyName = source.FriendlyName,
        };
    }

    public static MergeSuggestionDto ToDto(this MergeSuggestion suggestion)
    {
        return new MergeSuggestionDto(
            suggestion.Id,
            suggestion.LeftLogicalDeviceId,
            suggestion.RightLogicalDeviceId,
            (Reeve.Contracts.Devices.MergeMatchKind)suggestion.MatchKind,
            suggestion.MatchValue,
            suggestion.Dismissed
        );
    }
}
