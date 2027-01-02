using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class DeviceModelAlerts(
    IAlertRegistry alerts,
    ISystemClock clock,
    ILogger<DeviceModelAlerts> logger) : IDeviceModelAlerts
{
    private const string RehomedKind = "device.rehomed";
    private const string ExposureKind = "device.exposure_changed";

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
}
