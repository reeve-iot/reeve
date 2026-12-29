using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Application.Alerts;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.PluginAbstractions.Repairs;
using IssueSeverity = Reeve.PluginAbstractions.Repairs.IssueSeverity;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class CollapseStuckAlerts(
    ICollapseStuckFacts facts,
    IPluginIssueRegistryFactory registries,
    IOpenAlertReader openAlerts,
    DeviceFollowUpsRequest followUps,
    ILogger<CollapseStuckAlerts> logger) : ICollapseStuckAlerts
{
    public const string Code = "device.collapse_stuck";
    public const int Threshold = 5;

    private const string Kind = "plugin.issue";
    private const string NoErrorRecorded = "none recorded, see the log of the backend";

    public Task RaiseAsync(DeviceModelJob job, string lastError, CancellationToken cancellationToken) =>
        TryRaiseAsync(job, lastError, cancellationToken);

    private async Task<Exception?> TryRaiseAsync(DeviceModelJob job, string lastError, CancellationToken cancellationToken)
    {
        if (job.SourceId is not { } sourceId || job.Attempts < Threshold) return null;
        try
        {
            var replaced = CollapseWithRehome.ReadRequest(job.Options) is { } request
                ? request.Replacements.Select(item => item.OldSourceId).Concat(request.ReplacedSourceIds).Distinct(StringComparer.Ordinal).ToList()
                : [];
            var read = await facts.ReadAsync(sourceId, replaced, cancellationToken).ConfigureAwait(false);
            if (read is null) return null;
            var names = read.ReplacedNames.Count > 0 ? string.Join(", ", read.ReplacedNames.Select(name => $"'{name}'")) : "the replaced devices";
            await registries.Create(read.PluginInstanceId).RaiseIssueAsync(new IssueReport
            {
                Code = Code,
                Severity = IssueSeverity.Error,
                Subject = SubjectOf(job.Id),
                Message = $"The collapse of {names} into '{read.DeviceName}' keeps failing, so triggers and commands on the replaced devices do not work. Last error: {lastError}",
                FixHint = "The collapse keeps retrying at most hourly, and a cause that passes clears this alert by itself. " +
                    "Otherwise remove the replaced devices: the next attempt then completes and clears it, and the references the collapse would have moved " +
                    "must be repaired by hand. Report the last error.",
                Metadata = new Dictionary<string, object?>
                {
                    ["sourceId"] = sourceId, ["jobId"] = job.Id, ["attempts"] = job.Attempts,
                },
            }, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The stuck-collapse alert for source {SourceId} was not raised; the next failed attempt or run of the device follow-ups retries.", sourceId);
            return ex;
        }
    }

    public async Task ClearAsync(DeviceModelJob job, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var open in await OpenAsync(cancellationToken).ConfigureAwait(false))
                if (open.JobId == job.Id) await ClearOpenAsync(open, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The stuck-collapse alert of job {JobId} was not cleared; the device follow-ups are asked to clear it.", job.Id);
            await AskForFollowUpsAsync(job.Id).ConfigureAwait(false);
        }
    }

    private async Task AskForFollowUpsAsync(Guid jobId)
    {
        try
        {
            await followUps.AskAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The device follow-ups could not be asked to clear the stuck-collapse alert of job {JobId}; their next run clears it.", jobId);
        }
    }

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var open = await OpenAsync(cancellationToken).ConfigureAwait(false);
        var live = await facts.ReadLiveJobIdsAsync(open.Select(item => item.JobId).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        var cleared = 0;
        var failures = new List<Exception>();
        foreach (var stale in open.Where(item => !live.Contains(item.JobId)))
        {
            try
            {
                await ClearOpenAsync(stale, cancellationToken).ConfigureAwait(false);
                cleared++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The stuck-collapse alert of job {JobId} was not cleared.", stale.JobId);
                failures.Add(ex);
            }
        }

        var withAlert = open.Select(item => item.JobId).ToHashSet();
        foreach (var job in await facts.ReadStuckJobsAsync(Threshold, cancellationToken).ConfigureAwait(false))
        {
            if (!withAlert.Contains(job.Id)
                && await TryRaiseAsync(job, NoErrorRecorded, cancellationToken).ConfigureAwait(false) is { } failure)
            {
                failures.Add(failure);
            }
        }

        return failures.Count == 0
            ? cleared
            : throw new AggregateException($"{failures.Count} stuck-collapse alerts were not written.", failures);
    }

    private Task ClearOpenAsync(OpenStuckAlert open, CancellationToken cancellationToken)
        => registries.Create(open.PluginInstanceId).ClearIssueAsync(Code, SubjectOf(open.JobId), cancellationToken);

    private async Task<IReadOnlyList<OpenStuckAlert>> OpenAsync(CancellationToken cancellationToken)
    {
        var rows = await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false);
        var result = new List<OpenStuckAlert>();
        foreach (var row in rows)
        {
            if (!row.Parameters.TryGetValue("code", out var code) || code != Code) continue;
            if (row.Parameters.TryGetValue("pluginInstanceId", out var instance) && Guid.TryParse(instance, out var instanceId)
                && row.Parameters.TryGetValue("subject", out var subject) && Guid.TryParse(subject, out var jobId))
                result.Add(new OpenStuckAlert(instanceId, jobId));
        }
        return result;
    }

    private static string SubjectOf(Guid jobId) => jobId.ToString("D", CultureInfo.InvariantCulture);

    private sealed record OpenStuckAlert(Guid PluginInstanceId, Guid JobId);
}
