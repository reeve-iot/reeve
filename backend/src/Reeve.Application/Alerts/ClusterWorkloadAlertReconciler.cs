using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Application.Alerts;

public sealed class ClusterWorkloadAlertReconciler(
    IRetainedVolumeService retainedVolumes,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    ISystemClock clock,
    ILogger<ClusterWorkloadAlertReconciler> logger)
{
    private static readonly string[] Kinds = ["workload.volumes_awaiting_decision", "plugin.roll_incomplete"];

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<RetainedVolume> volumes;
        try
        {
            volumes = await retainedVolumes.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Cluster and workload alert reconciliation could not read its source state.");
            return;
        }

        IReadOnlyList<OpenAlertRef> open;
        try { open = await openAlerts.ListOpenAsync(Kinds, cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Cluster and workload alert reconciliation could not read open alerts.");
            return;
        }

        var desired = DesiredAlerts(volumes);

        var now = clock.UtcNow;
        foreach (var item in desired.Values)
            await RaiseDesiredAsync(item, now, cancellationToken).ConfigureAwait(false);

        foreach (var stale in open.Where(item => Kinds.Contains(item.Kind, StringComparer.Ordinal) && !desired.ContainsKey(item.Fingerprint)))
            await ClearStaleAsync(stale, now, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, (AlertFingerprint Fingerprint, IssueSeverity Severity, string Message, string? Metadata)> DesiredAlerts(
        IReadOnlyList<RetainedVolume> volumes)
    {
        var desired = new Dictionary<string, (AlertFingerprint Fingerprint, IssueSeverity Severity, string Message, string? Metadata)>();
        var volumeKind = AlertKindCatalog.All["workload.volumes_awaiting_decision"];
        foreach (var volume in volumes.Where(volume => volume.ClaimedByWorkloadInstanceId is null))
        {
            var fingerprint = AlertFingerprint.Create(volumeKind, new Dictionary<string, string?> { ["volumeId"] = volume.Id.ToString("D") });
            var name = string.IsNullOrWhiteSpace(volume.ResourceName) ? volume.VolumeId : volume.ResourceName;
            var message = AlertMessages.Fill(volumeKind.MessageTemplate, new Dictionary<string, string> { ["name"] = name });
            desired[fingerprint.Hash] = (fingerprint, IssueSeverity.Warning, message, null);
        }

        return desired;
    }

    private async Task RaiseDesiredAsync(
        (AlertFingerprint Fingerprint, IssueSeverity Severity, string Message, string? Metadata) item, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        try
        {
            var kind = AlertKindCatalog.All[item.Fingerprint.Kind];
            await alerts.RaiseAsync(new AlertRaiseRequest(item.Fingerprint, item.Severity,
                new AlertPayload(item.Message, null, null, kind.DocumentationPath, item.Metadata), now), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not raise {Kind} alert {Fingerprint}; the next pass retries.", item.Fingerprint.Kind, item.Fingerprint.Hash);
        }
    }

    private async Task ClearStaleAsync(OpenAlertRef stale, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try { await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not clear {Kind} alert {Fingerprint}; the next pass retries.", stale.Kind, stale.Fingerprint);
        }
    }
}
