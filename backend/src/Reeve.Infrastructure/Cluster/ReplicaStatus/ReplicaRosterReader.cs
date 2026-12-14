using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

public sealed class ReplicaRosterReader(
    IReplicaBootStateStore bootState,
    IClusterStatus status,
    TimeProvider time,
    IRecoveryReplicaIdentity identity,
    IOwnershipCoordinationMode coordination,
    IOptions<CoordinationOptions> options,
    ISystemClock clock,
    ILogger<ReplicaRosterReader> logger) : IReplicaRosterReader
{
    internal static readonly TimeSpan ReportStaleAfter = TimeSpan.FromSeconds(45);

    public async Task<ReplicaRoster> ReadAsync(CancellationToken cancellationToken = default)
    {
        var rows = await bootState.ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var read = await ClusterStatusReads.ReadBoundedAsync(status, time, cancellationToken).ConfigureAwait(false);
        var members = new List<ReplicaMember>();
        var leaseLive = new HashSet<string>(StringComparer.Ordinal);
        var agreeing = new HashSet<string>(StringComparer.Ordinal);
        var hostCounted = new HashSet<string>(StringComparer.Ordinal);
        var reports = new Dictionary<string, ReplicaStatusReport>(StringComparer.Ordinal);
        foreach (var member in read.Members)
        {
            var report = FreshReport(member, read.ReadAt);
            if (report is not null)
                reports[member.ReplicaId] = report;
            if (member.LeaseValid)
                leaseLive.Add(member.ReplicaId);
            if (ReplicaRunning.CountsAsHost(member))
                hostCounted.Add(member.ReplicaId);
            if (ReplicaRunning.CountsForAgreement(member, read.ReadAt))
                agreeing.Add(member.ReplicaId);
            if (ReplicaRunning.IsRunning(member))
                members.Add(new ReplicaMember(member.ReplicaId, member.Version, report?.ReportedAtUtc ?? (member.LeaseValid ? read.ReadAt : null)));
        }

        return ReplicaRoster.Compose(identity.ReplicaId, coordination.IsClustered, rows, members, reports, clock.UtcNow, options.Value.MissingReplicaWindow, leaseLive, agreeing, hostCounted);
    }

    private ReplicaStatusReport? FreshReport(ClusterMemberStatus member, DateTimeOffset readAt)
    {
        var section = member.Sections.FirstOrDefault(item => item.Name == ReeveStatusSection.SectionName);
        if (section is null || section.Age > ReportStaleAfter)
            return null;
        if (ReeveStatusValues.Parse(section.Values) is { } values)
            return values.ToReport(member.ReplicaId, member.Version, readAt - section.Age);
        logger.LogWarning("Ignoring an unreadable {Section} status section of replica {ReplicaId}.", ReeveStatusSection.SectionName, member.ReplicaId);
        return null;
    }
}
