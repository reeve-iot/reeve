using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DeviceIngestView : DeviceFacts
{
    private ImmutableArray<DeviceCapabilityResponse> capabilities;

    public required CapabilityAvailabilityDescriptor? OutboundDescriptor { get; init; }

    public IReadOnlyCollection<DeviceChannelLabel> ChannelLabels { get; init; } = [];

    public string? CriticalCapabilityKeysJson { get; init; }

    public CheckedAnnouncements CheckedAnnouncements { get; } = new();

    public ImmutableArray<DeviceCapabilityResponse>? Capabilities => capabilities.IsDefault ? null : capabilities;

    public void HoldCapabilities(ImmutableArray<DeviceCapabilityResponse> read) =>
        ImmutableInterlocked.InterlockedInitialize(ref capabilities, read);

    public CapabilityAvailabilityDescriptor? ActiveDescriptor => ActiveSource?.Descriptor;

    public string ActiveExternalId => ActiveSource?.ExternalId ?? "unknown";

    public CapabilityAvailabilityDescriptor? DescriptorOf(Guid sourceId) => SourceOf(sourceId)?.Descriptor;

    public CapabilityAvailabilityDescriptor? OutboundDescriptorOf(Guid sourceId) =>
        sourceId == ActiveSourceId
            ? OutboundDescriptor
            : DeviceDescriptors.WithDeviceOverrides(DescriptorOf(sourceId), ChannelLabels, CriticalCapabilityKeysJson);

    public static async Task<DeviceIngestView?> LoadAsync(
        ReeveDbContext dbContext,
        Guid logicalDeviceId,
        CancellationToken cancellationToken) =>
        (await LoadViewsAsync(dbContext.LogicalDevices.Where(d => d.Id == logicalDeviceId), cancellationToken)).SingleOrDefault();

    public static Task<IReadOnlyList<DeviceIngestView>> LoadAsync(
        ReeveDbContext dbContext,
        IReadOnlyCollection<Guid> logicalDeviceIds,
        CancellationToken cancellationToken) =>
        LoadViewsAsync(dbContext.LogicalDevices.Where(d => logicalDeviceIds.Contains(d.Id)), cancellationToken);

    private static async Task<IReadOnlyList<DeviceIngestView>> LoadViewsAsync(
        IQueryable<LogicalDevice> devices,
        CancellationToken cancellationToken)
    {
        var rows = await devices
            .AsNoTracking()
            .Select(d => new
            {
                d.Id,
                d.DeviceType,
                d.RetiredAtUtc,
                d.FreshnessTtlSecondsOverride,
                d.CriticalCapabilityKeysJson,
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
                ChannelLabels = d.ChannelLabels.ToList(),
            })
            .ToListAsync(cancellationToken);

        var views = new List<DeviceIngestView>(rows.Count);
        foreach (var row in rows)
        {
            var sources = SourcesOf(row.Sources);
            var activeSource = ActiveOf(sources, row.FailoverPolicy, row.LastActiveSourceId);

            views.Add(new DeviceIngestView
            {
                Id = row.Id,
                DeviceType = row.DeviceType,
                RetiredAtUtc = row.RetiredAtUtc,
                FreshnessTtlSecondsOverride = row.FreshnessTtlSecondsOverride,
                Sources = sources,
                ActiveSource = activeSource,
                OutboundDescriptor = DeviceDescriptors.WithDeviceOverrides(
                    (activeSource ?? DeviceDescriptors.NewestHeardWithDescriptor(sources, source => source.StoredCapturedAtUtc))?.Descriptor,
                    row.ChannelLabels,
                    row.CriticalCapabilityKeysJson),
                ChannelLabels = row.ChannelLabels,
                CriticalCapabilityKeysJson = row.CriticalCapabilityKeysJson,
            });
        }

        return views;
    }
}

internal sealed class DeviceIngestBatch(DeviceIngestViewCache shared)
{
    private readonly Dictionary<Guid, DeviceIngestView> views = [];

    public async ValueTask<DeviceIngestView?> GetAsync(Guid logicalDeviceId, CancellationToken cancellationToken)
    {
        if (views.TryGetValue(logicalDeviceId, out var cached))
        {
            return cached;
        }

        var view = await shared.GetAsync(logicalDeviceId, cancellationToken);
        if (view is not null)
        {
            views[logicalDeviceId] = view;
        }

        return view;
    }

    public void Evict(Guid logicalDeviceId)
    {
        views.Remove(logicalDeviceId);
        shared.EvictLocal(logicalDeviceId);
    }
}
