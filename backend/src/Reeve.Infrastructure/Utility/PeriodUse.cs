using Reeve.Application.Utility;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Utility;

internal sealed class PeriodUse(IMeterUseReader reader, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken ct)
{
    private readonly Dictionary<Guid, MeterUse> profiles = [];

    private readonly Dictionary<Guid, UsageResult> totals = [];

    public IReadOnlyDictionary<Guid, MeterUse> Profiles => profiles;

    public IReadOnlyDictionary<Guid, UsageResult> Totals => totals;

    public async Task LoadAsync(IReadOnlyCollection<UtilityMeter> meters) =>
        Add(await reader.ReadAsync(meters, fromUtc, toUtc, ct));

    public async Task LoadCountersAsync(IReadOnlyCollection<UtilityMeter> counters) =>
        Add(await reader.ReadCountersAsync(counters, fromUtc, toUtc, ct));

    private void Add(IReadOnlyDictionary<Guid, MeterUse> read)
    {
        foreach (var (meterId, use) in read)
        {
            profiles[meterId] = use;
            totals[meterId] = use.In(fromUtc, toUtc);
        }
    }
}
