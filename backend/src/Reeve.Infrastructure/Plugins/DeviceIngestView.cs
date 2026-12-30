using Microsoft.EntityFrameworkCore;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed record DeviceIngestSource(
    Guid Id,
    string ExternalId,
    SourceHealth Health,
    int Priority,
    CapabilityAvailabilityDescriptor? Descriptor,
    bool OfflineByHost = false) : IFailoverCandidate;

internal sealed class DeviceIngestView
{
    public required Guid Id { get; init; }

    public required string DeviceType { get; init; }

    public required int? FreshnessTtlSecondsOverride { get; init; }

    public required IReadOnlyList<DeviceIngestSource> Sources { get; init; }

    public required DeviceIngestSource? ActiveSource { get; init; }

    public required CapabilityAvailabilityDescriptor? OutboundActiveDescriptor { get; init; }

    public IReadOnlyCollection<DeviceChannelLabel> ChannelLabels { get; init; } = [];

    public string? CriticalCapabilityKeysJson { get; init; }

    public CheckedAnnouncements CheckedAnnouncements { get; } = new();

    public Guid? ActiveSourceId => ActiveSource?.Id;

    public CapabilityAvailabilityDescriptor? ActiveDescriptor => ActiveSource?.Descriptor;

    public DeviceAvailability Availability => ActiveSourceSelection.AvailabilityOf(ActiveSource?.Health);

    public string ActiveExternalId => ActiveSource?.ExternalId ?? "unknown";

    public CapabilityAvailabilityDescriptor? DescriptorOf(Guid sourceId)
    {
        foreach (var source in Sources)
        {
            if (source.Id == sourceId)
            {
                return source.Descriptor;
            }
        }

        return null;
    }

    public CapabilityAvailabilityDescriptor? OutboundDescriptorOf(Guid sourceId) =>
        sourceId == ActiveSourceId
            ? OutboundActiveDescriptor
            : Outbound(DescriptorOf(sourceId), ChannelLabels, CriticalCapabilityKeysJson);

    public static async Task<DeviceIngestView?> LoadAsync(
        ReeveDbContext dbContext,
        Guid logicalDeviceId,
        CancellationToken cancellationToken) =>
        (await LoadAsync(dbContext.LogicalDevices.Where(d => d.Id == logicalDeviceId), cancellationToken)).SingleOrDefault();

    public static Task<IReadOnlyList<DeviceIngestView>> LoadAsync(
        ReeveDbContext dbContext,
        IReadOnlyCollection<Guid> logicalDeviceIds,
        CancellationToken cancellationToken) =>
        LoadAsync(dbContext.LogicalDevices.Where(d => logicalDeviceIds.Contains(d.Id)), cancellationToken);

    private static async Task<IReadOnlyList<DeviceIngestView>> LoadAsync(
        IQueryable<LogicalDevice> devices,
        CancellationToken cancellationToken)
    {
        var rows = await devices
            .AsNoTracking()
            .Select(d => new
            {
                d.Id,
                d.DeviceType,
                d.FreshnessTtlSecondsOverride,
                d.CriticalCapabilityKeysJson,
                d.FailoverPolicy,
                d.LastActiveSourceId,
                Sources = d.Sources
                    .Select(s => new
                    {
                        s.Id,
                        s.ExternalId,
                        s.Health,
                        s.Priority,
                        s.OfflineByHost,
                        DescriptorJson = s.CurrentState == null ? null : s.CurrentState.CapabilityDescriptorJson,
                    })
                    .ToList(),
                ChannelLabels = d.ChannelLabels.ToList(),
            })
            .ToListAsync(cancellationToken);

        var views = new List<DeviceIngestView>(rows.Count);
        foreach (var row in rows)
        {
            var sources = new DeviceIngestSource[row.Sources.Count];
            for (var i = 0; i < sources.Length; i++)
            {
                var source = row.Sources[i];
                using (source.DescriptorJson)
                {
                    sources[i] = new DeviceIngestSource(
                        source.Id,
                        source.ExternalId,
                        source.Health,
                        source.Priority,
                        DeviceProjection.DeserializeAvailabilityDescriptor(source.DescriptorJson),
                        source.OfflineByHost);
                }
            }

            var activeSourceId = ActiveSourceSelection.Select(sources, row.FailoverPolicy, row.LastActiveSourceId);
            var activeSource = activeSourceId is null ? null : Array.Find(sources, s => s.Id == activeSourceId);

            views.Add(new DeviceIngestView
            {
                Id = row.Id,
                DeviceType = row.DeviceType,
                FreshnessTtlSecondsOverride = row.FreshnessTtlSecondsOverride,
                Sources = sources,
                ActiveSource = activeSource,
                OutboundActiveDescriptor = Outbound(activeSource?.Descriptor, row.ChannelLabels, row.CriticalCapabilityKeysJson),
                ChannelLabels = row.ChannelLabels,
                CriticalCapabilityKeysJson = row.CriticalCapabilityKeysJson,
            });
        }

        return views;
    }

    private static CapabilityAvailabilityDescriptor? Outbound(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyCollection<DeviceChannelLabel> channelLabels,
        string? criticalCapabilityKeysJson) =>
        CriticalCapabilityOverrides.Apply(ChannelLabelOverrides.Apply(descriptor, channelLabels), criticalCapabilityKeysJson);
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
