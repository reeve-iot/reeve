using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.BackendCluster.Fleet;

internal sealed class FleetReports(IBackendReplicas replicas, IReplicaRequests requests) : IFleetReports
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(4);

    public async Task<Application.ReplicaStatus.Fleet> ReadAsync(CancellationToken cancellationToken)
    {
        var self = replicas.Self.ReplicaId;
        var asked = await Task.WhenAll(replicas.Active.Select(replica => AskAsync(replica, self, cancellationToken))).ConfigureAwait(false);
        return new Application.ReplicaStatus.Fleet(asked.OfType<FleetReplica>().ToArray());
    }

    private async Task<FleetReplica?> AskAsync(ReplicaInfo replica, string self, CancellationToken cancellationToken)
    {
        var answer = await requests.AskAsync<ReadReplicaReport, ReplicaStatusReport>(
            replica.ReplicaId, new ReadReplicaReport(), AnswerLimit, cancellationToken).ConfigureAwait(false);
        return answer is ReplicaAnswer<ReplicaStatusReport>.Gone
            ? null
            : new FleetReplica(
                replica.ReplicaId,
                replica.Build,
                replica.Address,
                replica.StartedAt,
                replica.ReplicaId == self,
                (answer as ReplicaAnswer<ReplicaStatusReport>.Answered)?.Value);
    }
}
