using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Utility;

internal static class CountedMeters
{
    public static Task<Dictionary<Guid, Guid?>> LoadParentsAsync(ReeveDbContext dbContext, CancellationToken ct) =>
        dbContext.UtilityMeters
            .AsNoTracking()
            .Select(m => new { m.Id, m.ParentMeterId })
            .ToDictionaryAsync(m => m.Id, m => m.ParentMeterId, ct);

    public static List<UtilityMeter> WithoutMetersBehindSelected(
        IReadOnlyCollection<UtilityMeter> selected,
        IReadOnlyDictionary<Guid, Guid?> parents)
    {
        var selectedTypes = selected.ToDictionary(m => m.Id, m => m.UtilityType);
        return selected.Where(m => !HasSelectedAncestorOfItsType(m, selectedTypes, parents)).ToList();
    }

    public static ILookup<Guid, UtilityMeter> BehindNearestSelected(
        IReadOnlyCollection<UtilityMeter> selected,
        IReadOnlyDictionary<Guid, Guid?> parents)
    {
        var selectedIds = selected.Select(m => m.Id).ToHashSet();
        return selected
            .Select(meter => (Meter: meter, Ancestor: Ancestors(meter, parents).FirstOrDefault(selectedIds.Contains)))
            .Where(behind => behind.Ancestor != Guid.Empty)
            .ToLookup(behind => behind.Ancestor, behind => behind.Meter);
    }

    private static bool HasSelectedAncestorOfItsType(
        UtilityMeter meter,
        Dictionary<Guid, UtilityType> selectedTypes,
        IReadOnlyDictionary<Guid, Guid?> parents) =>
        Ancestors(meter, parents).Any(id => selectedTypes.TryGetValue(id, out var type) && type == meter.UtilityType);

    private static IEnumerable<Guid> Ancestors(UtilityMeter meter, IReadOnlyDictionary<Guid, Guid?> parents)
    {
        var ancestor = meter.ParentMeterId;
        for (var step = 0; ancestor is { } id && id != meter.Id && step <= parents.Count; step++)
        {
            yield return id;
            ancestor = parents.GetValueOrDefault(id);
        }
    }
}
