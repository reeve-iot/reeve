using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.PluginAbstractions.Alerts;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Repairs;
using IssueSeverity = Reeve.Domain.Entities.IssueSeverity;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class CollapseStuckAlerts(
    ReeveDbContext db,
    ICollapseStuckFacts facts,
    EfAlertRegistry alerts,
    IBusinessEvents events,
    IAuditWriter audit,
    ISystemAlertBus alertBus,
    ISystemClock clock) : ICollapseStuckAlerts, IFollow<CollapseJobChanged>
{
    public const string Code = "device.collapse_stuck";
    public const int Threshold = 5;

    public const string Interrupted = "the work stopped before it finished";

    private const string Kind = "plugin.issue";
    private const string NoErrorRecorded = "none recorded, see the log of the backend";
    private const int ErrorLength = 1000;

    private sealed record Stored(Guid SourceId, Guid JobId, int Attempts, string LastError);

    public async Task StoreAsync(DeviceModelJob job, string? lastError, Func<Task> write, CancellationToken cancellationToken)
    {
        if (job.Attempts < Threshold)
        {
            await write().ConfigureAwait(false);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await write().ConfigureAwait(false);
        events.Raise(db, new CollapseJobChanged(job.Id, Bounded(lastError)));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeviceModelJob?> ClaimAsync(Func<Task<DeviceModelJob?>> claim, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var job = await claim().ConfigureAwait(false);
        if (job is { Kind: DeviceModelJobKinds.Collapse, ResultReason: Interrupted, Attempts: > Threshold })
        {
            events.Raise(db, new CollapseJobChanged(job.Id, Interrupted));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return job;
    }

    internal static async Task NoteSourcesAsync(ReeveDbContext db, IBusinessEvents events, IQueryable<DeviceSource> changed,
        CancellationToken cancellationToken, Guid? collapsingSourceId = null)
    {
        var jobs = await db.DeviceModelJobs.AsNoTracking()
            .Where(job => job.Kind == DeviceModelJobKinds.Collapse && job.Attempts >= Threshold
                && (job.State == DeviceModelJobStates.Queued || job.State == DeviceModelJobStates.Running))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (jobs.Count == 0) return;
        var sources = await changed.AsNoTracking()
            .Select(source => new { source.Id, source.PluginInstanceId, source.ExternalId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = sources.Select(source => source.Id).ToHashSet();
        var externalIds = sources.Select(source => (source.PluginInstanceId, source.ExternalId)).ToHashSet();
        foreach (var job in jobs.Where(job => job.SourceId != collapsingSourceId && Names(job, ids, externalIds)))
            events.Raise(db, new CollapseJobChanged(job.Id, null));
    }

    private static bool Names(DeviceModelJob job, HashSet<Guid> sourceIds, HashSet<(Guid, string)> externalIds) =>
        (job.SourceId is { } reporter && sourceIds.Contains(reporter))
        || (CollapseWithRehome.ReadRequest(job.Options) is { } request
            && ReplacedBy(job).Any(externalId => externalIds.Contains((request.PluginInstanceId, externalId))));

    async Task IFollow<CollapseJobChanged>.HandleAsync(CollapseJobChanged happened, IEventContext context, CancellationToken ct)
    {
        var raised = await SettleAsync([happened.JobId], happened.LastError, ct).ConfigureAwait(false);
        PublishAfterCommit(raised, context);
    }

    internal async Task FollowRenameAsync(Guid deviceId, IEventContext context, CancellationToken cancellationToken)
    {
        var jobs = await JobsNamingAsync(deviceId, cancellationToken).ConfigureAwait(false);
        var raised = await SettleAsync(jobs, null, cancellationToken).ConfigureAwait(false);
        PublishAfterCommit(raised, context);
    }

    private void PublishAfterCommit(IReadOnlyList<RepairsIssueRaisedEvent> raised, IEventContext context)
    {
        if (raised.Count > 0)
            context.AfterCommit(token => PublishAsync(raised, token));
    }

    private async Task<IReadOnlyCollection<Guid>> JobsNamingAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var open = await OpenAsync(null, cancellationToken).ConfigureAwait(false);
        if (open.Count == 0) return [];
        var ids = open.Keys.ToArray();
        var jobs = await db.DeviceModelJobs.AsNoTracking().Where(job => ids.Contains(job.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var sources = await db.LogicalDevices.AsNoTracking().Where(device => device.Id == deviceId)
            .SelectMany(device => device.Sources).Select(source => new { source.Id, source.PluginInstanceId, source.ExternalId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ownIds = sources.Select(source => (Guid?)source.Id).ToHashSet();
        var own = sources.Select(source => (Instance: (Guid?)source.PluginInstanceId, source.ExternalId)).ToHashSet();
        return [.. jobs
            .Where(job => job.DeviceId == deviceId
                || ownIds.Contains(job.SourceId)
                || ReplacedBy(job).Any(externalId => own.Contains((open[job.Id].ToRecord().PluginInstanceId, externalId))))
            .Select(job => job.Id)];
    }

    private static List<string> ReplacedBy(DeviceModelJob job) =>
        CollapseWithRehome.ReadRequest(job.Options) is { } request
            ? request.Replacements.Select(item => item.OldSourceId).Concat(request.ReplacedSourceIds).Distinct(StringComparer.Ordinal).ToList()
            : [];

    public async Task<IReadOnlyList<RepairsIssueRaisedEvent>> SettleAsync(IReadOnlyCollection<Guid> jobIds, string? lastError, CancellationToken cancellationToken)
    {
        var ids = jobIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var jobs = await db.DeviceModelJobs.AsNoTracking()
            .Where(job => ids.Contains(job.Id) && job.Kind == DeviceModelJobKinds.Collapse
                && ((job.State == DeviceModelJobStates.Queued && job.Attempts >= Threshold)
                    || (job.State == DeviceModelJobStates.Running && job.Attempts > Threshold)))
            .ToDictionaryAsync(job => job.Id, cancellationToken).ConfigureAwait(false);
        var open = await OpenAsync(ids, cancellationToken).ConfigureAwait(false);
        var raises = new List<AlertRaiseRequest>();
        var clears = new List<string>();
        foreach (var id in ids)
        {
            var request = jobs.TryGetValue(id, out var job)
                ? await RequestForAsync(job, lastError ?? StoredError(open.GetValueOrDefault(id)), cancellationToken).ConfigureAwait(false)
                : null;
            if (request is not null) raises.Add(request);
            else if (open.TryGetValue(id, out var row)) clears.Add(row.Fingerprint);
        }

        await alerts.SettleWithinAsync(raises, clears, clock.UtcNow, cancellationToken).ConfigureAwait(false);
        return await RecordAsync(ids, open, cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var open = await OpenAsync(null, cancellationToken).ConfigureAwait(false);
        var stuck = await facts.ReadStuckJobsAsync(Threshold, cancellationToken).ConfigureAwait(false);
        var ids = open.Keys.Concat(stuck.Select(job => job.Id)).Distinct().ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var raised = await SettleAsync(ids, null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        await PublishAsync(raised, cancellationToken).ConfigureAwait(false);
        return ids.Length;
    }

    private async Task PublishAsync(IReadOnlyList<RepairsIssueRaisedEvent> raised, CancellationToken cancellationToken)
    {
        foreach (var alert in raised)
            await alertBus.PublishAsync(alert, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<RepairsIssueRaisedEvent>> RecordAsync(IReadOnlyCollection<Guid> jobIds,
        IReadOnlyDictionary<Guid, AlertRow> before, CancellationToken cancellationToken)
    {
        var after = await OpenAsync(jobIds, cancellationToken).ConfigureAwait(false);
        foreach (var (_, row) in before.Where(item => !after.ContainsKey(item.Key)))
            await AuditAsync("repairs.issue.cleared", row, cancellationToken).ConfigureAwait(false);

        var raised = new List<RepairsIssueRaisedEvent>();
        foreach (var (jobId, row) in after)
        {
            if (before.TryGetValue(jobId, out var previous) && previous.Message == row.Message) continue;
            await AuditAsync("repairs.issue.raised", row, cancellationToken).ConfigureAwait(false);
            var record = row.ToRecord();
            raised.Add(new RepairsIssueRaisedEvent(record.Id, record.PluginInstanceId!.Value, Code, record.Severity.ToString(),
                record.Payload.Message, record.Payload.FixHint, null, clock.UtcNow));
        }

        return raised;
    }

    private Task AuditAsync(string action, AlertRow row, CancellationToken cancellationToken)
    {
        var record = row.ToRecord();
        return audit.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, action, "PluginIssue", record.Id, new
        {
            pluginInstanceId = record.PluginInstanceId,
            code = Code,
            severity = record.Severity.ToString(),
            initiatedBy = "system",
        }), cancellationToken);
    }

    private async Task<Dictionary<Guid, AlertRow>> OpenAsync(IReadOnlyCollection<Guid>? jobIds, CancellationToken cancellationToken)
    {
        var rows = await db.AlertRows.AsNoTracking().Where(row => row.Kind == Kind && row.Active).ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var result = new Dictionary<Guid, AlertRow>();
        foreach (var row in rows)
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ParametersJson);
            if (parameters?.GetValueOrDefault("code") == Code && Guid.TryParse(parameters.GetValueOrDefault("subject"), out var jobId)
                && jobIds?.Contains(jobId) != false)
                result[jobId] = row;
        }

        return result;
    }

    private async Task<AlertRaiseRequest?> RequestForAsync(DeviceModelJob job, string lastError, CancellationToken cancellationToken)
    {
        if (job.SourceId is not { } sourceId) return null;
        if (await facts.ReadAsync(sourceId, ReplacedBy(job), cancellationToken).ConfigureAwait(false) is not { } read) return null;
        var names = read.ReplacedNames.Count > 0 ? string.Join(", ", read.ReplacedNames.Select(name => $"'{name}'")) : "the replaced devices";
        var message = $"The collapse of {names} into '{read.DeviceName}' keeps failing, so triggers and commands on the replaced devices do not work. Last error: {lastError}";
        const string FixHint = "The collapse keeps retrying at most hourly, and a cause that passes clears this alert by itself. " +
            "Otherwise remove the replaced devices: the next attempt then completes and clears it, and the references the collapse would have moved " +
            "must be repaired by hand. Report the last error.";
        var fingerprint = PluginIssueAlerts.FingerprintOf(read.PluginInstanceId, Code, job.Id.ToString("D", CultureInfo.InvariantCulture));
        var metadata = JsonSerializer.Serialize(new Stored(sourceId, job.Id, job.Attempts, lastError));
        return new AlertRaiseRequest(fingerprint, IssueSeverity.Error,
            new AlertPayload(message, FixHint, null, null, metadata), clock.UtcNow);
    }

    private static string StoredError(AlertRow? row) =>
        row?.ToRecord().Payload.MetadataJson is { } json && JsonSerializer.Deserialize<Stored>(json) is { LastError: { } error }
            ? error
            : NoErrorRecorded;

    private static string? Bounded(string? error) => error is { Length: > ErrorLength } ? error[..ErrorLength] : error;
}
