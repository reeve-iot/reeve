using Microsoft.EntityFrameworkCore;
using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal sealed class MeterReadings(
    ReeveDbContext dbContext,
    IConsumptionCalculationService consumption,
    DateTimeOffset fromUtc,
    DateTimeOffset toUtc,
    DateTimeOffset now,
    AutomationFreshnessOptions freshness,
    Func<UtilityMeter, bool> keepsSamples,
    CancellationToken ct)
{
    private readonly Dictionary<Guid, UsageResult> usage = [];

    private readonly Dictionary<Guid, IReadOnlyList<SamplePoint>> samples = [];

    private HashSet<Guid>? online;

    public IReadOnlyDictionary<Guid, UsageResult> Usage => usage;

    public IReadOnlyDictionary<Guid, IReadOnlyList<SamplePoint>> Samples => samples;

    public async Task<UsageResult> MeasureAsync(UtilityMeter meter)
    {
        if (usage.TryGetValue(meter.Id, out var known))
        {
            return known;
        }

        if (!keepsSamples(meter))
        {
            return usage[meter.Id] = await JudgeAsync(meter, await consumption.CalculateAsync(meter, fromUtc, toUtc, ct));
        }

        var read = await consumption.GetSamplesAsync(meter, fromUtc, toUtc, ct);
        samples[meter.Id] = read;
        return usage[meter.Id] = await JudgeAsync(meter, consumption.Calculate(read, meter.MeasurementKind, meter.Unit));
    }

    public async Task MeasureCountersAsync(IReadOnlyCollection<UtilityMeter> counters)
    {
        if (counters.Count == 0)
        {
            return;
        }

        foreach (var (meterId, read) in await consumption.GetCounterSamplesAsync(counters, fromUtc, toUtc, ct))
        {
            var meter = counters.First(m => m.Id == meterId);
            samples[meterId] = read;
            usage[meterId] = await JudgeAsync(meter, consumption.Calculate(read, meter.MeasurementKind, meter.Unit));
        }
    }

    private async Task<UsageResult> JudgeAsync(UtilityMeter meter, UsageResult result)
    {
        var oneReading = !result.Measured
            && meter.MeasurementKind == MeasurementKind.CumulativeCounter
            && result.Flags.Contains(UsageQualityFlag.SparseSamples);
        return oneReading && (await OnlineAsync()).Contains(meter.SourceDeviceId)
            ? result with { Measured = true }
            : result;
    }

    private async Task<HashSet<Guid>> OnlineAsync() =>
        online ??= (await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(device => device.Sources.Any(source => source.Health != SourceHealth.Offline))
            .Select(device => new
            {
                device.Id,
                device.DeviceType,
                device.FreshnessTtlSecondsOverride,
                LastReportAtUtc = device.Sources.Max(source => (DateTimeOffset?)source.CurrentState!.CapturedAtUtc),
            })
            .ToListAsync(ct))
            .Where(device => !HomeElectricity.IsGone(
                false, device.DeviceType, device.FreshnessTtlSecondsOverride, device.LastReportAtUtc, now, freshness))
            .Select(device => device.Id)
            .ToHashSet();
}
