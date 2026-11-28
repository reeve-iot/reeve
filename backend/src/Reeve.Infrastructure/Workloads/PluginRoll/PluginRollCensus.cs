using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public interface IPluginRollCensus
{
    Task<IReadOnlyList<RollCensusMember>> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class PluginRollCensus(
    IClusterStatus status,
    ReplicaProcessIdentity process,
    IOwnershipCoordinationMode coordinationMode,
    TimeProvider time) : IPluginRollCensus
{
    public async Task<IReadOnlyList<RollCensusMember>> ReadAsync(CancellationToken cancellationToken = default)
    {
        var self = process.Local;
        if (!coordinationMode.IsClustered)
        {
            return [new RollCensusMember(self.ReplicaId, self.ProcessId)];
        }

        var read = await ClusterStatusReads.ReadBoundedAsync(status, time, cancellationToken).ConfigureAwait(false);
        var counted = read.Members.Where(ReplicaCounted.IsCounted).ToList();
        if (!counted.Any(member => string.Equals(member.ReplicaId, self.ReplicaId, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("The cluster members omit this replica; plugin roll census is incomplete.");
        }

        return [.. counted.Select(member => string.Equals(member.ReplicaId, self.ReplicaId, StringComparison.Ordinal)
            ? new RollCensusMember(self.ReplicaId, self.ProcessId)
            : new RollCensusMember(member.ReplicaId, ProcessOf(member)))];
    }

    private static Guid ProcessOf(ClusterMemberStatus member)
    {
        var section = member.Sections.FirstOrDefault(item => item.Name == ReeveStatusSection.SectionName);
        if (section is not null && section.Age <= ReplicaRosterReader.ReportStaleAfter
            && ReeveStatusValues.Parse(section.Values) is { } values)
        {
            return values.ProcessId;
        }

        throw new InvalidOperationException(
            $"Replica {member.ReplicaId} has no fresh {ReeveStatusSection.SectionName} status section; plugin roll census is incomplete.");
    }
}
