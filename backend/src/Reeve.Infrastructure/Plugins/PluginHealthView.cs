using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

public enum PluginHealthCause
{
    Plugin = 0,
    Workload,
    Session,
    Pool,
}

public sealed record ComposedPluginHealth(
    PluginHealthStatus Status,
    string? Message,
    string? ReplicaId,
    PluginHealthCause Cause = PluginHealthCause.Plugin,
    bool SessionLost = false,
    DateTimeOffset? ReportedAtUtc = null,
    string? SupervisorState = null);

public interface IPluginHealthView
{
    Task<IReadOnlyDictionary<Guid, ComposedPluginHealth>> ReadAsync(IReadOnlyCollection<PluginInstance> instances, CancellationToken cancellationToken);
}

public sealed partial class PluginHealthView(
    IPluginFaultSnapshot plugins,
    IReplicaIdentity replica,
    IOwnershipCoordinationMode coordination,
    IReplicaRosterReader roster,
    IWorkloadInstanceRepository workloads,
    IAdapterSessionPresence sessions,
    IWorkloadPresenceStore presence,
    TimeProvider time,
    PoolAbsenceRule poolAbsence,
    PoolFailures poolFailures,
    IPoolAlertFacts poolFacts,
    ILogger<PluginHealthView> logger) : IPluginHealthView
{
    public const string DisabledMessage = "The instance is disabled.";

    public static readonly TimeSpan FirstReportGrace = TimeSpan.FromMinutes(2);

    public async Task<IReadOnlyDictionary<Guid, ComposedPluginHealth>> ReadAsync(
        IReadOnlyCollection<PluginInstance> instances, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, ComposedPluginHealth>(instances.Count);
        var enabled = instances.Where(instance => instance.IsEnabled).ToArray();
        foreach (var instance in instances.Where(instance => !instance.IsEnabled))
            result[instance.Id] = new ComposedPluginHealth(PluginHealthStatus.Unknown, DisabledMessage, null);
        if (enabled.Length == 0)
            return result;

        var read = await ReadRosterAsync(cancellationToken).ConfigureAwait(false);
        var live = read is null;
        var published = read is null
            ? await ReadLiveReportAsync(enabled, cancellationToken).ConfigureAwait(false)
            : PublishedHealthOf(read);
        var reportTimes = read is null ? null : ReportTimesOf(read);
        var awayPools = read is null ? null : await ReadAwayPoolsAsync(read, cancellationToken).ConfigureAwait(false);
        var rowsByInstance = await ReadRowsAsync(enabled, cancellationToken).ConfigureAwait(false);
        var standingFaults = live ? plugins.StandingFaults().ToDictionary(fault => fault.InstanceId) : null;
        foreach (var instance in enabled)
        {
            var reports = ReportsOf(published, instance.Id);
            var rows = rowsByInstance.GetValueOrDefault(instance.Id) ?? [];
            var owner = rows.Count == 0 ? null : await OwnerAsync(rows, cancellationToken).ConfigureAwait(false);
            var session = rows.Count == 0
                ? new AdapterSessionRead(AdapterSessionReading.NotSessionInstance, [])
                : await ReadSessionAsync(rows, cancellationToken).ConfigureAwait(false);
            var picked = PluginHealthComposition.Pick(reports, owner, reportTimes);
            result[instance.Id] = PluginHealthComposition.Compose(
                picked,
                rows.Select(row => new WorkloadHealthFact(row.WorkloadId, row.State, row.StateMessage)).ToArray(),
                new SessionFact(session.Reading, session.SessionRows.Select(row => row.State).ToArray()),
                awaitingFirstReport: picked.ReplicaId is null && time.GetUtcNow() - instance.UpdatedAtUtc < FirstReportGrace,
                poolNotRunningText: PoolNotRunningText(instance, standingFaults, awayPools));
        }

        return result;
    }

    private string? PoolNotRunningText(
        PluginInstance instance, Dictionary<Guid, StandingPluginFault>? standingFaults, IReadOnlySet<string>? awayPools)
    {
        if (poolAbsence.IsUnplaced(instance.PluginTypeId))
            return PooledCallFailures.TypeUnplacedText(instance.PluginTypeId);
        if (standingFaults is not null)
            return poolAbsence.Of(instance.PluginTypeId, standingFaults.GetValueOrDefault(instance.Id)) is { } absence
                ? poolFailures.PoolNotRunningHealth(absence.PoolId, absence.Presence)
                : null;
        return awayPools is not null && poolAbsence.PooledPoolOf(instance.PluginTypeId) is { } poolId && awayPools.Contains(poolId)
            ? poolFailures.NoReplicaHostsHealth(poolId)
            : null;
    }

    private async Task<IReadOnlySet<string>?> ReadAwayPoolsAsync(ReplicaRoster read, CancellationToken cancellationToken)
    {
        try
        {
            var facts = await poolFacts.ReadAsync(cancellationToken).ConfigureAwait(false);
            return ClusterPoolAbsence.Of(facts, read, time.GetUtcNow()).Select(away => away.PoolId).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The pools could not be read; no instance reads a pool as its cause.");
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<PluginInstanceHealthStatus>>> ReadLiveReportAsync(
        IReadOnlyList<PluginInstance> enabled, CancellationToken cancellationToken)
    {
        var own = await plugins.HealthOfAsync(enabled.Select(instance => instance.Id).ToArray(), cancellationToken).ConfigureAwait(false);
        return new Dictionary<string, IReadOnlyList<PluginInstanceHealthStatus>>(StringComparer.Ordinal) { [replica.ReplicaId] = own };
    }

    private static Dictionary<string, PluginInstanceHealthStatus> ReportsOf(
        IReadOnlyDictionary<string, IReadOnlyList<PluginInstanceHealthStatus>> published, Guid instanceId)
    {
        var reports = new Dictionary<string, PluginInstanceHealthStatus>(StringComparer.Ordinal);
        foreach (var (replicaId, health) in published)
        {
            if (health.FirstOrDefault(item => item.InstanceId == instanceId) is { } report)
                reports[replicaId] = report;
        }

        return reports;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<PluginInstanceHealthStatus>> PublishedHealthOf(ReplicaRoster read) =>
        read.Reports.Values.Where(report => report.PluginHealth is not null)
            .ToDictionary(report => report.ReplicaId, report => report.PluginHealth!, StringComparer.Ordinal);

    private static Dictionary<string, DateTimeOffset> ReportTimesOf(ReplicaRoster read) =>
        read.Reports.Values.ToDictionary(report => report.ReplicaId, report => report.ReportedAtUtc, StringComparer.Ordinal);

    private async Task<ReplicaRoster?> ReadRosterAsync(CancellationToken cancellationToken)
    {
        if (!coordination.IsClustered)
            return null;
        try
        {
            return await roster.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The replicas' published plugin health could not be read; this replica answers with its own report.");
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<WorkloadInstance>>> ReadRowsAsync(
        IReadOnlyList<PluginInstance> enabled, CancellationToken cancellationToken)
    {
        if (enabled.Count == 1)
        {
            var rows = await workloads.ListByPluginInstanceAsync(enabled[0].Id, cancellationToken).ConfigureAwait(false);
            return new Dictionary<Guid, IReadOnlyList<WorkloadInstance>> { [enabled[0].Id] = rows };
        }

        var wanted = enabled.Select(instance => instance.Id).ToHashSet();
        return (await workloads.ListAllAsync(cancellationToken).ConfigureAwait(false))
            .Where(row => wanted.Contains(row.GroupInstanceId))
            .GroupBy(row => row.GroupInstanceId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<WorkloadInstance>)group.ToList());
    }

    private async Task<string?> OwnerAsync(IReadOnlyList<WorkloadInstance> rows, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var row in rows)
            {
                if (await presence.TryGetAsync(row.Id, cancellationToken).ConfigureAwait(false) is { } entry)
                    return entry.ReplicaId;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(exception, "The session owner of a plugin instance's workloads could not be read.");
        }

        return null;
    }

    private async Task<AdapterSessionRead> ReadSessionAsync(IReadOnlyList<WorkloadInstance> rows, CancellationToken cancellationToken)
    {
        try
        {
            return await sessions.ReadRowsAsync(rows, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogAdapterSessionUnreadable(logger, exception, rows[0].GroupInstanceId);
            return new AdapterSessionRead(AdapterSessionReading.Unknown, []);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The adapter session of plugin instance {InstanceId} could not be read.")]
    private static partial void LogAdapterSessionUnreadable(ILogger logger, Exception exception, Guid instanceId);
}

public sealed record WorkloadHealthFact(string WorkloadId, WorkloadInstanceState State, string? StateMessage);

public sealed record SessionFact(AdapterSessionReading Reading, IReadOnlyList<WorkloadInstanceState> SessionWorkloadStates);

public static class PluginHealthComposition
{
    public readonly record struct PickedReport(string? ReplicaId, PluginHealthStatus Status, string? Message, DateTimeOffset? ReportedAtUtc = null, string? SupervisorState = null);

    public const string NoReportMessage = "No replica reports this instance running yet.";

    public static int Rank(PluginHealthStatus status) => status switch
    {
        PluginHealthStatus.Faulted => 5,
        PluginHealthStatus.Unhealthy => 4,
        PluginHealthStatus.Degraded => 3,
        PluginHealthStatus.NotConfigured => 2,
        PluginHealthStatus.Healthy => 1,
        _ => 0,
    };

    public static PickedReport Pick(
        IReadOnlyDictionary<string, PluginInstanceHealthStatus> reportsByReplica, string? sessionOwnerReplicaId,
        IReadOnlyDictionary<string, DateTimeOffset>? reportTimes = null)
    {
        var reports = reportsByReplica
            .Select(pair => new PickedReport(
                pair.Key, Parse(pair.Value.Status), pair.Value.Message,
                reportTimes is not null && reportTimes.TryGetValue(pair.Key, out var reportedAt) ? reportedAt : null,
                pair.Value.SupervisorState))
            .OrderByDescending(report => Rank(report.Status))
            .ThenBy(report => report.ReplicaId, StringComparer.Ordinal)
            .ToArray();
        if (reports.Length == 0)
            return new PickedReport(null, PluginHealthStatus.Unknown, NoReportMessage);
        if (reports[0].Status == PluginHealthStatus.Faulted)
            return reports[0];
        return sessionOwnerReplicaId is not null && reports.FirstOrDefault(report => report.ReplicaId == sessionOwnerReplicaId) is { ReplicaId: not null } owner
            ? owner
            : reports[0];
    }

    public static ComposedPluginHealth Compose(
        PickedReport report, IReadOnlyList<WorkloadHealthFact> workloads, SessionFact session, bool awaitingFirstReport = false,
        string? poolNotRunningText = null)
    {
        var status = report.Status;
        var cause = PluginHealthCause.Plugin;
        var aggregate = WorkloadHealthAggregation.AggregateHealth(workloads.Select(workload => workload.State));
        var fromWorkloads = StatusFromWorkloads(workloads.Count, aggregate);
        if (fromWorkloads is { } workloadStatus && Rank(workloadStatus) > Rank(status))
        {
            status = workloadStatus;
            cause = PluginHealthCause.Workload;
        }

        var reasons = WorkloadReasons(workloads, aggregate);

        var sessionLost = session.Reading == AdapterSessionReading.Absent && !awaitingFirstReport && !SessionAbsenceExplained(session);
        if (sessionLost)
        {
            reasons.Add("Its adapter session is not connected on any replica, so its devices cannot be reached.");
            if (Rank(PluginHealthStatus.Unhealthy) > Rank(status))
            {
                status = PluginHealthStatus.Unhealthy;
                cause = PluginHealthCause.Session;
            }
        }

        if (poolNotRunningText is not null && report.Status is PluginHealthStatus.Faulted or PluginHealthStatus.Unhealthy or PluginHealthStatus.Unknown)
            return new ComposedPluginHealth(PluginHealthStatus.Faulted, poolNotRunningText, null, PluginHealthCause.Pool, sessionLost, SupervisorState: report.SupervisorState);

        var replicaId = cause == PluginHealthCause.Plugin ? report.ReplicaId : null;
        var reportedAt = replicaId is null ? null : report.ReportedAtUtc;
        if (reasons.Count == 0)
            return new ComposedPluginHealth(status, report.Message, replicaId, cause, sessionLost, reportedAt, report.SupervisorState);
        var own = string.IsNullOrWhiteSpace(report.Message) ? "" : $" Plugin: {report.Message}";
        return new ComposedPluginHealth(status, string.Join(' ', reasons) + own, replicaId, cause, sessionLost, reportedAt, report.SupervisorState);
    }

    private static PluginHealthStatus? StatusFromWorkloads(int workloadCount, WorkloadInstanceState? aggregate) =>
        workloadCount == 0 ? (PluginHealthStatus?)null : aggregate switch
        {
            WorkloadInstanceState.Failed => PluginHealthStatus.Unhealthy,
            WorkloadInstanceState.Degraded or WorkloadInstanceState.VersionSkew or WorkloadInstanceState.Unknown => PluginHealthStatus.Degraded,
            WorkloadInstanceState.PendingConfiguration or WorkloadInstanceState.AdoptionPending => PluginHealthStatus.NotConfigured,
            null => PluginHealthStatus.Degraded,
            _ => null,
        };

    private static List<string> WorkloadReasons(IReadOnlyList<WorkloadHealthFact> workloads, WorkloadInstanceState? aggregate)
    {
        var reasons = new List<string>();
        if (workloads.Count > 0 && aggregate is null)
            reasons.Add("All of its workloads are suspended.");
        foreach (var workload in workloads.OrderBy(item => item.WorkloadId, StringComparer.Ordinal))
        {
            if (Reason(workload) is { } reason)
                reasons.Add(reason);
        }

        return reasons;
    }

    private static bool SessionAbsenceExplained(SessionFact session) =>
        session.SessionWorkloadStates.Any(state => state is WorkloadInstanceState.Deploying or WorkloadInstanceState.Switching
            or WorkloadInstanceState.PendingConfiguration or WorkloadInstanceState.AdoptionPending
            or WorkloadInstanceState.Suspended or WorkloadInstanceState.Terminating);

    private static string? Reason(WorkloadHealthFact workload)
    {
        var detail = string.IsNullOrWhiteSpace(workload.StateMessage) ? "" : $": {workload.StateMessage.Trim().TrimEnd('.')}";
        return workload.State switch
        {
            WorkloadInstanceState.Failed => $"Workload '{workload.WorkloadId}' is Failed{detail}. Redeploy it from the plugin's deployment tab.",
            WorkloadInstanceState.Degraded or WorkloadInstanceState.VersionSkew or WorkloadInstanceState.Unknown => $"Workload '{workload.WorkloadId}' is {workload.State}{detail}.",
            WorkloadInstanceState.PendingConfiguration => $"Workload '{workload.WorkloadId}' waits for its required parameters{detail}.",
            WorkloadInstanceState.AdoptionPending => $"Workload '{workload.WorkloadId}' waits for its adoption to be confirmed{detail}.",
            WorkloadInstanceState.Deploying or WorkloadInstanceState.Switching => $"Workload '{workload.WorkloadId}' is {workload.State}.",
            _ => null,
        };
    }

    private static PluginHealthStatus Parse(string status) =>
        Enum.TryParse<PluginHealthStatus>(status, ignoreCase: false, out var parsed) && Enum.IsDefined(parsed) ? parsed : PluginHealthStatus.Unknown;
}
