using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Application.Alerts;

public sealed class FailedWorkloadAlerts(
    IWorkloadInstanceRepository workloads,
    IOpenAlertReader openAlerts,
    IAlertLookup alertLookup,
    IAlertRegistry alerts,
    IWorkloadDiagnosticsSinkFactory diagnostics,
    ISystemClock clock,
    ILogger<FailedWorkloadAlerts> logger)
{
    public static readonly TimeSpan RaiseAfter = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan ServingHold = TimeSpan.FromMinutes(2);

    private const string Kind = "workload.diagnostic";

    private const string ReasonKey = "reason";

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (await ReadStateAsync(cancellationToken).ConfigureAwait(false) is not var (rows, open, details))
            return;

        var now = clock.UtcNow;
        var outages = new HashSet<string>(StringComparer.Ordinal);
        var served = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            await ReconcileRowAsync(row, open, now, outages, served, cancellationToken).ConfigureAwait(false);

        foreach (var orphan in open.Values)
        {
            if (!orphan.Parameters.TryGetValue("pluginInstanceId", out var rawInstanceId) || !Guid.TryParse(rawInstanceId, out var instanceId))
                continue;
            await GuardAsync(instanceId, () => diagnostics.Create(instanceId).ClearAsync(orphan.Parameters["code"], cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var (instanceId, code, _) in details.Where(detail => outages.Contains(detail.OutageFingerprint)))
            await GuardAsync(instanceId, () => ResetSeverityAsync(instanceId, code, IssueSeverity.Info, now, cancellationToken),
                cancellationToken).ConfigureAwait(false);

        foreach (var (instanceId, code, _) in details.Where(detail => served.Contains(detail.OutageFingerprint)
                     && PluginIssueAlerts.IsCrashLoopCode(detail.Code)))
            await GuardAsync(instanceId, () => ResetSeverityAsync(instanceId, code, IssueSeverity.Warning, now, cancellationToken),
                cancellationToken).ConfigureAwait(false);
    }

    private async Task<(IReadOnlyList<WorkloadInstance> Rows, Dictionary<string, OpenAlertRef> Open,
        List<(Guid InstanceId, string Code, string OutageFingerprint)> Details)?> ReadStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var rows = await workloads.ListAllAsync(cancellationToken).ConfigureAwait(false);
            var diagnosticAlerts = await openAlerts.ListOpenAsync([Kind], cancellationToken).ConfigureAwait(false);
            var open = diagnosticAlerts
                .Where(alert => alert.Parameters.TryGetValue("code", out var code) && PluginIssueAlerts.WorkloadOfUnavailableCode(code) is not null)
                .ToDictionary(alert => alert.Fingerprint, StringComparer.Ordinal);
            var details = new List<(Guid InstanceId, string Code, string OutageFingerprint)>(
                diagnosticAlerts.Select(OutageDetail).OfType<(Guid, string, string)>());
            return (rows, open, details);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Workload outage alerts could not read the workloads or the open alerts; the next pass retries.");
            return null;
        }
    }

    private async Task ReconcileRowAsync(WorkloadInstance row, Dictionary<string, OpenAlertRef> open, DateTimeOffset now,
        HashSet<string> outages, HashSet<string> served, CancellationToken cancellationToken)
    {
        var code = PluginIssueAlerts.WorkloadUnavailableCode(row.WorkloadId);
        var fingerprint = PluginIssueAlerts.FingerprintOf(row.GroupInstanceId, code).Hash;
        var isOpen = open.Remove(fingerprint, out var current);
        var inStateFor = now - row.LastTransitionAtUtc;
        var opens = !isOpen && row.State == WorkloadInstanceState.Failed && inStateFor >= RaiseAfter;
        var serves = isOpen && IsServing(row.State) && inStateFor >= ServingHold;
        var closes = isOpen && (IsStopped(row.State) || serves);
        var newReason = HasNewFailureReason(row, isOpen, current);
        var done = await GuardAsync(row.Id, async () =>
        {
            var sink = diagnostics.Create(row.GroupInstanceId);
            if (opens || newReason) await sink.RaiseAsync(Diagnostic(row, code), cancellationToken).ConfigureAwait(false);
            else if (closes) await sink.ClearAsync(code, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        if (isOpen ? !(closes && done) : opens && done) outages.Add(fingerprint);
        if (serves && done) served.Add(fingerprint);
    }

    private static bool HasNewFailureReason(WorkloadInstance row, bool isOpen, OpenAlertRef? current) =>
        isOpen && row.State == WorkloadInstanceState.Failed && !string.IsNullOrWhiteSpace(row.StateMessage)
        && !string.Equals(row.StateMessage, ReasonOf(current!.MetadataJson), StringComparison.Ordinal);

    private async Task ResetSeverityAsync(Guid instanceId, string code, IssueSeverity severity, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fingerprint = PluginIssueAlerts.FingerprintOf(instanceId, code);
        var detail = await alertLookup.FindAsync(fingerprint.Hash, cancellationToken).ConfigureAwait(false);
        if (detail is not { State: AlertState.Open } || detail.Severity == severity) return;
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, severity, detail.Payload, now, PluginAuthored: true, OnlyWhileOpen: true),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string? ReasonOf(string? metadataJson)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return null;
        using var document = JsonDocument.Parse(metadataJson);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty(ReasonKey, out var reason) && reason.ValueKind == JsonValueKind.String
            ? reason.GetString()
            : null;
    }

    private static (Guid InstanceId, string Code, string OutageFingerprint)? OutageDetail(OpenAlertRef alert)
    {
        if (!alert.Parameters.TryGetValue("code", out var code)
            || PluginIssueAlerts.OutageCodeFolding(code) is not { } outageCode
            || !alert.Parameters.TryGetValue("pluginInstanceId", out var rawInstanceId) || !Guid.TryParse(rawInstanceId, out var instanceId))
            return null;
        return (instanceId, code, PluginIssueAlerts.FingerprintOf(instanceId, outageCode).Hash);
    }

    private async Task<bool> GuardAsync(Guid subjectId, Func<Task> action, CancellationToken cancellationToken)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not reconcile the outage alert of workload {SubjectId}; the next pass retries.", subjectId);
            return false;
        }
    }

    private static bool IsServing(WorkloadInstanceState state) =>
        state is WorkloadInstanceState.Healthy or WorkloadInstanceState.ExternallyManaged;

    private static bool IsStopped(WorkloadInstanceState state) =>
        state is WorkloadInstanceState.Suspended or WorkloadInstanceState.Terminating;

    private static WorkloadDiagnostic Diagnostic(WorkloadInstance row, string code)
    {
        var detail = string.IsNullOrWhiteSpace(row.StateMessage) ? "." : $": {row.StateMessage}";
        return new()
        {
            Code = code,
            Severity = WorkloadDiagnosticSeverity.Error,
            Message = $"Workload '{row.WorkloadId}' failed and stopped serving{detail}",
            FixHint = "Redeploy it from the plugin's Deployment tab. This alert clears once the workload has been serving again for "
                + $"{ServingHold.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes.",
            Metadata = new Dictionary<string, object?>
            {
                ["workloadId"] = row.WorkloadId,
                ["instanceId"] = row.Id.ToString(),
                ["state"] = row.State.ToString(),
                [ReasonKey] = row.StateMessage,
            },
        };
    }
}
