using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Analytics;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility.Hours;

internal sealed class HeldUntilReader(ReeveDbContext db, AutomationFreshnessOptions freshness)
{
    public async Task<IReadOnlyDictionary<Guid, Held>> ReadAsync(
        IReadOnlyCollection<MeterSource> meters,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (meters.Count == 0) return new Dictionary<Guid, Held>();

        var ids = meters.Select(meter => meter.DeviceId).Distinct().ToList();
        var devices = await db.LogicalDevices.AsNoTracking()
            .Where(device => ids.Contains(device.Id))
            .Select(device => new
            {
                device.Id,
                device.DeviceType,
                device.FreshnessTtlSecondsOverride,
                Sources = device.Sources
                    .Where(source => source.CurrentState != null)
                    .Select(source => new
                    {
                        source.Health,
                        source.CurrentState!.CapturedAtUtc,
                        source.CurrentState.TypedStateJson,
                        source.CurrentState.CapabilityDescriptorJson,
                    })
                    .ToList(),
            })
            .AsSingleQuery()
            .ToListAsync(ct);

        var byDevice = devices.ToDictionary(
            device => device.Id,
            device => (
                device.DeviceType,
                device.FreshnessTtlSecondsOverride,
                LastReportAtUtc: device.Sources.Max(source => (DateTimeOffset?)source.CapturedAtUtc),
                Sources: device.Sources
                    .Select(source => (
                        source.Health,
                        source.CapturedAtUtc,
                        Keys: HeldCapabilityKeys.Of(source.TypedStateJson, source.CapabilityDescriptorJson)))
                    .ToList()));

        return meters.ToDictionary(meter => meter.MeterId, Held (meter) =>
        {
            if (!byDevice.TryGetValue(meter.DeviceId, out var device)) return new Held.LastHeard(null);

            var holding = device.Sources.Where(source => source.Keys?.Contains(meter.Property) ?? true).ToList();
            var held = holding.Any(source => source.Health != SourceHealth.Offline)
                && (meter.Kind == MeasurementKind.InstantaneousPower
                    || !HomeElectricity.IsGone(
                        false, device.DeviceType, device.FreshnessTtlSecondsOverride, device.LastReportAtUtc, now, freshness));
            return held ? new Held.Now() : new Held.LastHeard(holding.Max(source => (DateTimeOffset?)source.CapturedAtUtc));
        });
    }
}
