using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public interface IPluginRollCensus
{
    Task<IReadOnlyList<RollCensusMember>> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class PluginRollCensus(IFleetReports reports) : IPluginRollCensus
{
    public async Task<IReadOnlyList<RollCensusMember>> ReadAsync(CancellationToken cancellationToken = default)
    {
        var fleet = await reports.ReadAsync(cancellationToken).ConfigureAwait(false);
        return [.. fleet.Replicas.Select(replica => new RollCensusMember(replica.ReplicaId, ProcessOf(replica)))];
    }

    private static Guid ProcessOf(FleetReplica replica) => replica.Report?.ProcessId
        ?? throw new InvalidOperationException(
            $"Replica {replica.ReplicaId} did not answer with its report; plugin roll census is incomplete.");
}
