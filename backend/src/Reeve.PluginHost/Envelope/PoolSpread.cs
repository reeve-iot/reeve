using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Core.Internal;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.PoolCluster;
using Reeve.PluginHost.Supervision;

namespace Reeve.PluginHost.Envelope;

internal sealed partial class PoolSpread(
    IGrainFactory grains,
    IClusterMembershipService membership,
    IClusterManifestProvider manifests,
    ILogger logger)
{
    private static readonly IComparer<SiloAddress> ByAddress =
        Comparer<SiloAddress>.Create((left, right) => string.CompareOrdinal(left.ToParsableString(), right.ToParsableString()));

    public async Task<SpreadAnswer> RunAsync(PoolObserved observed)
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

        var running = observed.Instances
            .Where(instance => instance.State is InstanceState.Running)
            .ToDictionary(instance => grains.GetGrain<IPluginInstanceGrain>(instance.InstanceId).GetGrainId(), instance => instance.InstanceId);
        var silos = active.Select(member => member.SiloAddress).ToArray();
        var activations = await grains.GetGrain<IManagementGrain>(0).GetDetailedGrainStatistics(hostsIds: silos).ConfigureAwait(true);
        var moves = SpreadPlanner.Plan(
            silos,
            activations.Where(activation => running.ContainsKey(activation.GrainId)).Select(activation => (running[activation.GrainId], activation.SiloAddress)),
            ByAddress);
        foreach (var move in moves)
        {
            _ = MoveAsync(move);
        }

        return new SpreadAnswer.Moving(moves.Count);
    }

    private async Task MoveAsync(SpreadMove<SiloAddress> move)
    {
        try
        {
            RequestContext.Set(IPlacementDirector.PlacementHintKey, move.To);
            await grains.GetGrain<IPluginInstanceGrain>(move.InstanceId).AsReference<IGrainManagementExtension>().MigrateOnIdle().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNotMoved(logger, exception, move.InstanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin instance {InstanceId} could not be asked to move to another replica; it stays where it is.")]
    private static partial void LogNotMoved(ILogger logger, Exception exception, Guid instanceId);
}
