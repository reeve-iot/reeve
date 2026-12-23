using Reeve.Application.ReplicaStatus;

namespace Reeve.Tests.Shared;

internal sealed class FixedFleetReports : IFleetReports
{
    private readonly Dictionary<string, ReplicaStatusReport?> replicas = new(StringComparer.Ordinal);

    public Exception? Failure { get; set; }

    public int Reads { get; private set; }

    public static FixedFleetReports Of(params (string ReplicaId, ReplicaStatusReport? Report)[] replicas)
    {
        var fleet = new FixedFleetReports();
        foreach (var (replicaId, report) in replicas)
            fleet.replicas[replicaId] = report;
        return fleet;
    }

    public void Set(ReplicaStatusReport report) => replicas[report.ReplicaId] = report;

    public void Silence(string replicaId) => replicas[replicaId] = null;

    public void Leave(string replicaId) => replicas.Remove(replicaId);

    public Task<Fleet> ReadAsync(CancellationToken cancellationToken)
    {
        Reads++;
        return Failure is { } failure
            ? Task.FromException<Fleet>(failure)
            : Task.FromResult(new Fleet([.. replicas.Select(pair =>
                new FleetReplica(pair.Key, "test", "127.0.0.1", DateTimeOffset.UnixEpoch, false, pair.Value))]));
    }
}
