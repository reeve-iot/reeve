using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class DeviceModelAlerts(
    IDeviceModelFindingStore store,
    IAlertRegistry alerts,
    IAuditWriter auditWriter,
    ISystemClock clock,
    ILogger<DeviceModelAlerts> logger) : IDeviceModelAlerts
{
    private const string DeviceKind = "device.dependencies_broken";
    private const string AutomationKind = "automation.disabled";
    private const string ResumedKind = "automation.resumed";
    private const string RehomedKind = "device.rehomed";
    private const string ExposureKind = "device.exposure_changed";

    internal static AlertFingerprint FingerprintOfDevice(Guid deviceId) =>
        AlertFingerprint.Create(AlertKindCatalog.All[DeviceKind], new Dictionary<string, string?> { ["deviceId"] = deviceId.ToString("D") });

    public Task SyncDevicesAsync(IEnumerable<Guid> deviceIds, CancellationToken cancellationToken) =>
        SyncEachAsync(deviceIds, cancellationToken);

    public async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        var deviceIds = await store.ReadAlertReconciliationDeviceIdsAsync(cancellationToken).ConfigureAwait(false);
        var failures = await SyncEachAsync(deviceIds, cancellationToken).ConfigureAwait(false);
        foreach (var automationId in await store.ReadStaleDisabledAutomationAlertIdsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await ClearDisabledAsync(automationId, null, cancellationToken).ConfigureAwait(false) is { } failure)
                failures.Add(failure);
        }

        return failures.Count == 0
            ? deviceIds.Count
            : throw new AggregateException($"{failures.Count} alerts about devices and disabled automations were not written.", failures);
    }

    private async Task<List<Exception>> SyncEachAsync(IEnumerable<Guid> deviceIds, CancellationToken cancellationToken)
    {
        var failures = new List<Exception>();
        foreach (var deviceId in deviceIds.Distinct())
        {
            try
            {
                await SyncDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "The device alert for {DeviceId} was not updated; the device follow-ups repair it.", deviceId);
                failures.Add(exception);
            }
        }

        return failures;
    }

    public async Task AutomationHoldsChangedAsync(IReadOnlyCollection<HoldChange> changes, Guid? workflowId,
        CancellationToken cancellationToken)
    {
        foreach (var change in changes)
        {
            switch (change)
            {
                case HoldChange.Stopped stopped:
                    await StoppedAsync(stopped, workflowId, cancellationToken).ConfigureAwait(false);
                    break;
                case HoldChange.Reworded reworded:
                    await RewordedAsync(reworded, cancellationToken).ConfigureAwait(false);
                    break;
                case HoldChange.Resumed resumed:
                    await ResumedAsync(resumed, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private async Task StoppedAsync(HoldChange.Stopped change, Guid? workflowId, CancellationToken cancellationToken)
    {
        try
        {
            await RaiseDisabledAsync(change.AutomationId, change.Name, change.Holds, false, cancellationToken).ConfigureAwait(false);
            var reason = string.Join(", ", change.Holds.Select(hold => hold.Reason));
            var detail = string.Join("; ", change.Holds.Select(hold => hold.Detail).OfType<string>());
            object details = (workflowId, detail) switch
            {
                ({ } workflow, not "") => new { Reason = reason, WorkflowId = workflow, Detail = detail },
                ({ } workflow, _) => new { Reason = reason, WorkflowId = workflow },
                (null, not "") => new { Reason = reason, Detail = detail },
                _ => new { Reason = reason },
            };
            await auditWriter.WriteAsync(new Reeve.Application.Auditing.AuditEntry(null, "automation.disabled", "Automation", change.AutomationId, details),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The disabled-automation alert for {AutomationId} was not recorded.", change.AutomationId);
        }
    }

    private async Task RewordedAsync(HoldChange.Reworded change, CancellationToken cancellationToken)
    {
        try
        {
            await RaiseDisabledAsync(change.AutomationId, change.Name, change.Holds, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The disabled-automation alert for {AutomationId} was not updated.", change.AutomationId);
        }
    }

    private Task RaiseDisabledAsync(Guid automationId, string name, IReadOnlyList<AutomationHoldFact> holds, bool onlyWhileOpen,
        CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[AutomationKind];
        var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = automationId.ToString("D") });
        var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string>
        {
            ["name"] = name,
            ["reason"] = string.Join("; ", holds.Select(hold => AutomationDisabledReasons.Explain(hold.Reason, hold.Detail))),
        });
        return alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error,
            new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow, OnlyWhileOpen: onlyWhileOpen),
            cancellationToken: cancellationToken);
    }

    private async Task ResumedAsync(HoldChange.Resumed change, CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[ResumedKind];
        try
        {
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = change.AutomationId.ToString("D") });
            var message = AlertMessages.Fill(kind.MessageTemplate, new Dictionary<string, string> { ["name"] = change.Name });
            await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Info,
                new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await alerts.ClearAsync(fingerprint.Hash, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The resumed-automation event for {AutomationId} was not recorded.", change.AutomationId);
        }

        await AutomationDisabledClearedAsync(change.AutomationId, cancellationToken, change.AtUtc).ConfigureAwait(false);
    }

    public async Task DeviceRehomedAsync(DeviceRehomeAnnouncement rehome, CancellationToken cancellationToken)
    {
        try
        {
            var kind = AlertKindCatalog.All[RehomedKind];
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?>
            {
                ["deviceId"] = rehome.OldDeviceId.ToString("D"),
                ["targetDeviceId"] = rehome.TargetDeviceId.ToString("D"),
            });
            var template = rehome.OldRetired && kind.RetiredSubjectMessageTemplate is { } retired ? retired : kind.MessageTemplate;
            if (string.Equals(rehome.OldDeviceName, rehome.TargetDeviceName, StringComparison.Ordinal))
                template = template.Replace("moved to '{replacement}'", "moved to another device of the same name")
                    .Replace("still point at '{device}'", "still point at the device it left");
            var message = AlertMessages.Fill(template, new Dictionary<string, string>
            {
                ["device"] = rehome.OldDeviceName,
                ["replacement"] = rehome.TargetDeviceName,
            });
            await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Warning,
                new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await alerts.ClearAsync(fingerprint.Hash, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The re-home event for device {DeviceId} was not recorded.", rehome.OldDeviceId);
        }
    }

    public async Task DeviceExposureChangedAsync(DeviceExposureAnnouncement exposure, CancellationToken cancellationToken)
    {
        try
        {
            var kind = AlertKindCatalog.All[ExposureKind];
            var fingerprint = AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["deviceId"] = exposure.DeviceId.ToString("D") });
            var message = ExposureMessage(kind, exposure);
            await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Warning,
                new AlertPayload(message, null, null, kind.DocumentationPath, null), clock.UtcNow),
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await alerts.ClearAsync(fingerprint.Hash, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The exposure-change event for device {DeviceId} was not recorded.", exposure.DeviceId);
        }
    }

    internal static string ExposureMessage(AlertKindDefinition kind, DeviceExposureAnnouncement exposure)
    {
        var template = kind.MessageTemplate;
        var entries = exposure.Annotation.Entries;
        var parts = new List<string>();
        foreach (var (change, label) in new[] { (ExposureChange.Removed, "removed"), (ExposureChange.ReIdentified, "re-identified"), (ExposureChange.ReadOnly, "read-only") })
        {
            var count = entries.Count(entry => entry.Change == change);
            if (count > 0) parts.Add($"{count} {label}");
        }
        var total = entries.Count(entry => entry.Change is ExposureChange.Removed or ExposureChange.ReIdentified or ExposureChange.ReadOnly);
        if (total == 1) template = template.Replace("{n} Matter endpoints", "{n} Matter endpoint");
        var message = AlertMessages.Fill(template, new Dictionary<string, string>
        {
            ["device"] = exposure.DeviceName,
            ["n"] = total.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["summary"] = string.Join(", ", parts),
        });
        return exposure.EndpointNumbersLost ? message + kind.RelocationSuffix : message;
    }

    public Task AutomationDisabledClearedAsync(Guid automationId, CancellationToken cancellationToken, DateTimeOffset? unlessSeenAfter = null) =>
        ClearDisabledAsync(automationId, unlessSeenAfter, cancellationToken);

    private async Task<Exception?> ClearDisabledAsync(Guid automationId, DateTimeOffset? unlessSeenAfter, CancellationToken cancellationToken)
    {
        try
        {
            var fingerprint = AlertFingerprint.Create(AlertKindCatalog.All[AutomationKind],
                new Dictionary<string, string?> { ["automationId"] = automationId.ToString("D") });
            await alerts.ClearAsync(fingerprint.Hash, clock.UtcNow, unlessSeenAfter, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "The disabled-automation alert for {AutomationId} was not cleared.", automationId);
            return exception;
        }
    }

    private async Task SyncDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var kind = AlertKindCatalog.All[DeviceKind];
        var fingerprint = FingerprintOfDevice(deviceId);
        await using var held = await store.HoldDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        var summary = await store.ReadDeviceAlertSummaryAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (summary is null || summary.OpenErrorObjectCount == 0)
        {
            await alerts.ClearAsync(fingerprint.Hash, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
            return;
        }

        var message = Render(kind, summary);
        var metadata = JsonSerializer.Serialize(new
        {
            findings = summary.Findings.Select(item => new { objectType = item.ObjectType, objectId = item.ObjectId, code = item.Code }),
        });
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, IssueSeverity.Error,
            new AlertPayload(message, null, null, kind.DocumentationPath, metadata), clock.UtcNow),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static string Render(AlertKindDefinition kind, DeviceAlertSummary summary)
    {
        var template = summary.IsRetired && kind.RetiredSubjectMessageTemplate is { } retired ? retired : kind.MessageTemplate;
        if (summary.IsRetired && summary.ReplacementName is null)
            template = template.Replace("'{replacement}'", "a device that has since been removed");
        return AlertMessages.Fill(template, new Dictionary<string, string>
        {
            ["device"] = summary.DeviceName,
            ["replacement"] = summary.ReplacementName ?? string.Empty,
            ["n"] = summary.OpenErrorObjectCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });
    }
}
