using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.PluginHost.Supervision;

namespace Reeve.PluginHost.Envelope;

internal sealed class PoolSpread(
    IGrainFactory grains,
    IClusterMembershipService membership,
    IClusterManifestProvider manifests,
    SupervisorCore core,
    TimeProvider clock)
{
    private static readonly IComparer<SiloAddress> ByAddress =
        Comparer<SiloAddress>.Create((left, right) => string.CompareOrdinal(left.ToParsableString(), right.ToParsableString()));

    private bool planning;

    public async Task<SpreadAnswer> RunAsync()
    {
        var active = membership.CurrentSnapshot.Members.Values
            .Where(member => member.Status == SiloStatus.Active && manifests.Current.Silos.ContainsKey(member.SiloAddress))
            .ToList();
        if (active.Count < 2)
        {
            return new SpreadAnswer.Refused(
                SpreadRefusals.TooFewReplicasCode,
                "The pool has fewer than two active replicas, so there is nothing to spread over. Set the replica count of the pool to 2 or more, wait until the replicas are active, and try again.");
        }

        if (active.Select(member => PoolSiloName.BuildOf(member.Name)).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            return new SpreadAnswer.Refused(
                SpreadRefusals.MixedBuildsCode,
                "The active replicas of the pool run different builds, so an update of the pool is under way. Try again once the update ends.");
        }

        if (planning || core.MovesUnderWay)
        {
            return new SpreadAnswer.Refused(
                SpreadRefusals.UnderWayCode,
                "A spread of the pool is under way: plugins it moved have not started yet. Try again once they run.");
        }

        planning = true;
        try
        {
            return await MoveAsync([.. active.Select(member => member.SiloAddress)]).ConfigureAwait(true);
        }
        finally
        {
            planning = false;
        }
    }

    private async Task<SpreadAnswer> MoveAsync(SiloAddress[] silos)
    {
        using var limit = new CancellationTokenSource(SupervisorTimings.SpreadBudget, clock);
        var running = core.Observed().Instances
            .Where(instance => instance.State is InstanceState.Running)
            .ToDictionary(instance => grains.GetGrain<IPluginInstanceGrain>(instance.InstanceId).GetGrainId());
        var activations = await grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics(hostsIds: silos).WaitAsync(limit.Token).ConfigureAwait(true);
        var moves = SpreadPlanner.Plan(
            silos,
            activations.Where(activation => running.ContainsKey(activation.GrainId)).Select(activation => (running[activation.GrainId].InstanceId, activation.SiloAddress)),
            ByAddress);
        var incarnations = running.Values.ToDictionary(instance => instance.InstanceId, instance => instance.Incarnation);
        var moved = await core.MoveAsync(
            [.. moves.Select(move => new Migration(move.InstanceId, incarnations[move.InstanceId], () => AskAsync(move)))],
            limit.Token).ConfigureAwait(true);
        return new SpreadAnswer.Moving(moved);
    }

    private Task AskAsync(SpreadMove<SiloAddress> move)
    {
        var instance = grains.GetGrain<IPluginInstanceGrain>(move.InstanceId).AsReference<IGrainManagementExtension>();
        RequestContext.Set(IPlacementDirector.PlacementHintKey, move.To);
        try
        {
            return instance.MigrateOnIdle().AsTask();
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }
}
