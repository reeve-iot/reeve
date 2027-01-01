using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility;

internal sealed class FakeMeterUseReader : IMeterUseReader
{
    public Dictionary<Guid, MeterUse> Uses { get; } = [];

    public Func<UtilityMeter, MeterUse> Otherwise { get; set; } =
        meter => MeterUse.Of(meter.MeasurementKind, meter.Unit, []);

    public List<IReadOnlyList<UtilityMeter>> Reads { get; } = [];

    public List<IReadOnlyList<UtilityMeter>> CounterReads { get; } = [];

    public Task<IReadOnlyDictionary<Guid, MeterUse>> ReadAsync(
        IReadOnlyCollection<UtilityMeter> meters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct) =>
        Answer(Reads, meters);

    public Task<IReadOnlyDictionary<Guid, MeterUse>> ReadCountersAsync(
        IReadOnlyCollection<UtilityMeter> counters, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct) =>
        Answer(CounterReads, counters);

    private Task<IReadOnlyDictionary<Guid, MeterUse>> Answer(
        List<IReadOnlyList<UtilityMeter>> reads, IReadOnlyCollection<UtilityMeter> meters)
    {
        reads.Add([.. meters]);
        IReadOnlyDictionary<Guid, MeterUse> answer = meters.ToDictionary(
            meter => meter.Id, meter => Uses.TryGetValue(meter.Id, out var use) ? use : Otherwise(meter));
        return Task.FromResult(answer);
    }
}
