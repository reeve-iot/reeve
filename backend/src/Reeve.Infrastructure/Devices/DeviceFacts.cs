using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices;

internal sealed record DeviceSourceFacts(
    Guid Id,
    Guid PluginInstanceId,
    string ExternalId,
    string DeviceType,
    SourceHealth Health,
    int Priority,
    CapabilityAvailabilityDescriptor? Descriptor,
    bool OfflineByHost = false,
    DateTimeOffset? StoredCapturedAtUtc = null,
    DateTimeOffset? StoredLastSeenAtUtc = null) : IFailoverCandidate;

internal sealed record DeviceSourceRow(
    Guid Id,
    Guid PluginInstanceId,
    string ExternalId,
    string DeviceType,
    SourceHealth Health,
    int Priority,
    bool OfflineByHost,
    JsonDocument? DescriptorJson,
    DateTimeOffset? CapturedAtUtc,
    DateTimeOffset? LastSeenAtUtc);

internal class DeviceFacts
{
    public required Guid Id { get; init; }

    public required string DeviceType { get; init; }

    public required DateTimeOffset? RetiredAtUtc { get; init; }

    public required int? FreshnessTtlSecondsOverride { get; init; }

    public required IReadOnlyList<DeviceSourceFacts> Sources { get; init; }

    public required DeviceSourceFacts? ActiveSource { get; init; }

    public Guid? ActiveSourceId => ActiveSource?.Id;

    public DeviceAvailability Availability => ActiveSourceSelection.AvailabilityOf(ActiveSource?.Health);

    public bool IsRetired => RetiredAtUtc is not null;

    public DeviceSourceFacts? SourceOf(Guid sourceId)
    {
        foreach (var source in Sources)
        {
            if (source.Id == sourceId)
            {
                return source;
            }
        }

        return null;
    }

    public static async Task<DeviceFacts?> LoadAsync(IQueryable<LogicalDevice> one, CancellationToken cancellationToken)
    {
        var row = await one
            .AsNoTracking()
            .Select(d => new
            {
                d.Id,
                d.DeviceType,
                d.RetiredAtUtc,
                d.FreshnessTtlSecondsOverride,
                d.FailoverPolicy,
                d.LastActiveSourceId,
                Sources = d.Sources
                    .Select(s => new DeviceSourceRow(
                        s.Id,
                        s.PluginInstanceId,
                        s.ExternalId,
                        s.DeviceType,
                        s.Health,
                        s.Priority,
                        s.OfflineByHost,
                        s.CurrentState == null ? null : s.CurrentState.CapabilityDescriptorJson,
                        s.CurrentState == null ? null : s.CurrentState.CapturedAtUtc,
                        s.CurrentState == null ? null : s.CurrentState.LastSeenAtUtc))
                    .ToList(),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        var sources = SourcesOf(row.Sources);
        return new DeviceFacts
        {
            Id = row.Id,
            DeviceType = row.DeviceType,
            RetiredAtUtc = row.RetiredAtUtc,
            FreshnessTtlSecondsOverride = row.FreshnessTtlSecondsOverride,
            Sources = sources,
            ActiveSource = ActiveOf(sources, row.FailoverPolicy, row.LastActiveSourceId),
        };
    }

    public static DeviceFacts Of(LogicalDevice loaded)
    {
        var sources = loaded.Sources
            .Select(s => new DeviceSourceFacts(
                s.Id,
                s.PluginInstanceId,
                s.ExternalId,
                s.DeviceType,
                s.Health,
                s.Priority,
                DeviceProjection.DeserializeAvailabilityDescriptor(s.CurrentState?.CapabilityDescriptorJson),
                s.OfflineByHost,
                s.CurrentState?.CapturedAtUtc,
                s.CurrentState?.LastSeenAtUtc))
            .ToArray();
        return new DeviceFacts
        {
            Id = loaded.Id,
            DeviceType = loaded.DeviceType,
            RetiredAtUtc = loaded.RetiredAtUtc,
            FreshnessTtlSecondsOverride = loaded.FreshnessTtlSecondsOverride,
            Sources = sources,
            ActiveSource = ActiveOf(sources, loaded.FailoverPolicy, loaded.LastActiveSourceId),
        };
    }

    protected static DeviceSourceFacts[] SourcesOf(IReadOnlyList<DeviceSourceRow> rows)
    {
        var sources = new DeviceSourceFacts[rows.Count];
        for (var i = 0; i < sources.Length; i++)
        {
            var row = rows[i];
            using (row.DescriptorJson)
            {
                sources[i] = new DeviceSourceFacts(
                    row.Id,
                    row.PluginInstanceId,
                    row.ExternalId,
                    row.DeviceType,
                    row.Health,
                    row.Priority,
                    DeviceProjection.DeserializeAvailabilityDescriptor(row.DescriptorJson),
                    row.OfflineByHost,
                    row.CapturedAtUtc,
                    row.LastSeenAtUtc);
            }
        }

        return sources;
    }

    protected static DeviceSourceFacts? ActiveOf(
        DeviceSourceFacts[] sources, FailoverPolicy policy, Guid? lastActiveSourceId)
    {
        var activeSourceId = ActiveSourceSelection.Select(sources, policy, lastActiveSourceId);
        return activeSourceId is null ? null : Array.Find(sources, s => s.Id == activeSourceId);
    }
}
