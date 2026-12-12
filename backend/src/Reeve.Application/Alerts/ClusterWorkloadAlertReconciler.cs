using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Application.Alerts;

public sealed class ClusterWorkloadAlertReconciler(
    IReplicaBootStateStore bootStates,
    IRetainedVolumeService retainedVolumes,
    IAlertRegistry alerts,
    IOpenAlertReader openAlerts,
    IWorkloadUpdateReadService updates,
    IPluginRollAlertClearer rollAlerts,
    ISystemClock clock,
    ILogger<ClusterWorkloadAlertReconciler> logger)
{
    private static readonly string[] Kinds = ["cluster.boot_failing", "workload.volumes_awaiting_decision", "plugin.roll_incomplete"];

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ReplicaBootStateRow> replicas;
        IReadOnlyList<RetainedVolume> volumes;
        try
        {
            replicas = await bootStates.ReadAllAsync(cancellationToken).ConfigureAwait(false);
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

        var desired = DesiredAlerts(replicas, volumes);

        var now = clock.UtcNow;
        foreach (var item in desired.Values)
            await RaiseDesiredAsync(item, now, cancellationToken).ConfigureAwait(false);

        foreach (var stale in open.Where(item => Kinds.Contains(item.Kind, StringComparer.Ordinal) && !desired.ContainsKey(item.Fingerprint)))
            await ClearStaleAsync(stale, now, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, (AlertFingerprint Fingerprint, IssueSeverity Severity, string Message, string? Metadata)> DesiredAlerts(
        IReadOnlyList<ReplicaBootStateRow> replicas, IReadOnlyList<RetainedVolume> volumes)
    {
        var desired = new Dictionary<string, (AlertFingerprint Fingerprint, IssueSeverity Severity, string Message, string? Metadata)>();
        var bootKind = AlertKindCatalog.All["cluster.boot_failing"];
        foreach (var replica in replicas.Where(row => row.ConsecutiveFailures > 0 && !BootRefusal.IsRefusal(row.LastFailureReason)))
        {
            var fingerprint = AlertFingerprint.Create(bootKind, new Dictionary<string, string?> { ["replica"] = replica.ReplicaId });
            var reason = string.IsNullOrWhiteSpace(replica.LastFailureReason) ? "no reason recorded" : replica.LastFailureReason;
            var message = AlertMessages.Fill(bootKind.MessageTemplate, new Dictionary<string, string>
            {
                ["replica"] = replica.ReplicaId,
                ["n"] = replica.ConsecutiveFailures.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["reason"] = reason,
            });
            desired[fingerprint.Hash] = (fingerprint, IssueSeverity.Error, message, null);
        }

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
        if (stale.Kind == "plugin.roll_incomplete")
        {
            if (!await IsRollTerminalAsync(stale, cancellationToken).ConfigureAwait(false)) return;
            try { await ClearRollAlertAsync(stale, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not clear terminal roll alert {Fingerprint}; the next pass retries.", stale.Fingerprint);
            }
            return;
        }
        try { await alerts.ClearAsync(stale.Fingerprint, now, cancellationToken: cancellationToken).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not clear {Kind} alert {Fingerprint}; the next pass retries.", stale.Kind, stale.Fingerprint);
        }
    }

    private Task ClearRollAlertAsync(OpenAlertRef alert, CancellationToken cancellationToken)
    {
        if (!alert.Parameters.TryGetValue("pluginInstanceId", out var rawInstanceId)
            || !Guid.TryParse(rawInstanceId, out var instanceId)
            || instanceId == Guid.Empty
            || !alert.Parameters.TryGetValue("workload", out var workload)
            || string.IsNullOrWhiteSpace(workload)
            || !TryGetRollIntentId(alert.MetadataJson, out var intentId))
        {
            logger.LogWarning("Holding roll alert {Fingerprint}: its identity or intent metadata is incomplete.", alert.Fingerprint);
            return Task.CompletedTask;
        }

        return rollAlerts.ClearRollAsync(instanceId, $"workload.{workload}.module_swap_incomplete", intentId, cancellationToken);
    }

    private async Task<bool> IsRollTerminalAsync(OpenAlertRef alert, CancellationToken cancellationToken)
    {
        if (!TryGetRollIntentId(alert.MetadataJson, out var intentId))
        {
            logger.LogWarning("Holding roll alert {Fingerprint}: its intent id is missing or invalid.", alert.Fingerprint);
            return false;
        }

        try
        {
            var intent = await updates.GetIntentAsync(intentId, cancellationToken).ConfigureAwait(false);
            return intent is { IsTerminal: true };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Holding roll alert {Fingerprint}: intent {IntentId} could not be read.",
                alert.Fingerprint, intentId);
            return false;
        }
    }

    private static bool TryGetRollIntentId(string? metadataJson, out Guid intentId) =>
        RollAlertMetadata.TryReadIntentId(metadataJson, out intentId);
}
