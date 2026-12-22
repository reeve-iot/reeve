using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class GrainMoves
{
    public static SiloAddress? Target(ISiloStatusOracle silos)
    {
        var others = silos.GetApproximateSiloStatuses(onlyActive: true).Keys
            .Where(silo => !silo.Equals(silos.SiloAddress))
            .ToList();
        return others.Count == 0 ? null : others[Random.Shared.Next(others.Count)];
    }

    public static IDisposable Toward(SiloAddress target)
    {
        RequestContext.Set(IPlacementDirector.PlacementHintKey, target);
        return new Hint();
    }

    private sealed class Hint : IDisposable
    {
        public void Dispose() => RequestContext.Remove(IPlacementDirector.PlacementHintKey);
    }
}
