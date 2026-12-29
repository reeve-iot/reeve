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

    public static async Task<DeviceIngestView?> LoadAsync(
        ReeveDbContext dbContext,
        Guid logicalDeviceId,
        CancellationToken cancellationToken)
    {
        var row = await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => d.Id == logicalDeviceId)
            .Select(d => new
            {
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
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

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

        return new DeviceIngestView
        {
            Id = logicalDeviceId,
            DeviceType = row.DeviceType,
            FreshnessTtlSecondsOverride = row.FreshnessTtlSecondsOverride,
            Sources = sources,
            ActiveSource = activeSource,
            OutboundActiveDescriptor = CriticalCapabilityOverrides.Apply(
                ChannelLabelOverrides.Apply(activeSource?.Descriptor, row.ChannelLabels),
                row.CriticalCapabilityKeysJson),
        };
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
