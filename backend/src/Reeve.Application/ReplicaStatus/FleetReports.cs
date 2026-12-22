namespace Reeve.Application.ReplicaStatus;

public interface IFleetReports
{
    Task<Fleet> ReadAsync(CancellationToken cancellationToken);
}

public sealed record FleetReplica(
    string ReplicaId,
    string Build,
    string Address,
    DateTimeOffset StartedAtUtc,
    bool IsCurrent,
    ReplicaStatusReport? Report);

public sealed class Fleet
{
    public Fleet(IReadOnlyList<FleetReplica> replicas)
    {
        Replicas = replicas.OrderBy(replica => replica.ReplicaId, StringComparer.Ordinal).ToArray();
        Active = Replicas.Select(replica => replica.ReplicaId).ToArray();
        Silent = Replicas.Where(replica => replica.Report is null).Select(replica => replica.ReplicaId).ToArray();
        var reports = new Dictionary<string, ReplicaStatusReport>(StringComparer.Ordinal);
        foreach (var replica in Replicas)
        {
            if (replica.Report is { } report)
            {
                reports[replica.ReplicaId] = report;
            }
        }

        Reports = reports;
    }

    public IReadOnlyList<FleetReplica> Replicas { get; }

    public IReadOnlyList<string> Active { get; }

    public IReadOnlyDictionary<string, ReplicaStatusReport> Reports { get; }

    public IReadOnlyList<string> Silent { get; }
}

public sealed record ReadReplicaReport;

public sealed record ReadReplicaLogs(int Count);

public sealed record StopReplica(string RequestedBy);

public sealed record StopAccepted;
