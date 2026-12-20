using Orleans;
using Orleans.Concurrency;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Placement;

namespace Reeve.PluginHost.Envelope;

[GenerateSerializer, Immutable, SuppressReferenceTracking, Alias("reeve.pool.SiloKeyPlacement")]
internal sealed class SiloKeyPlacement : PlacementStrategy
{
    public static SiloKeyPlacement Singleton { get; } = new();
}

[AttributeUsage(AttributeTargets.Class)]
internal sealed class SiloKeyPlacementAttribute() : PlacementAttribute(SiloKeyPlacement.Singleton);

internal sealed class SiloKeyPlacementDirector : IPlacementDirector
{
    public Task<SiloAddress> OnAddActivation(PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
    {
        var named = SiloAddress.FromParsableString(target.GrainIdentity.Key.ToString());
        return context.GetCompatibleSilos(target).Contains(named)
            ? Task.FromResult(named)
            : throw new SiloHoldsNoReleaseGrainException();
    }
}

[GenerateSerializer, Alias("reeve.pool.SiloHoldsNoReleaseGrainException")]
internal sealed class SiloHoldsNoReleaseGrainException()
    : Exception("The silo named by the grain key is not an active silo that hosts the release grain.");
