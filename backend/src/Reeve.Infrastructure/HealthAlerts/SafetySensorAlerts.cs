using System.Collections.Concurrent;
using System.Collections.Immutable;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;

namespace Reeve.Infrastructure.HealthAlerts;

internal sealed class SafetySensorAlerts(
    IConfigView<DeviceState> devices,
    IConfigView<OpenAlertState> openAlerts,
    IConfigView<PluginConfig> plugins,
    DeviceIngestViewCache views,
    ISystemClock clock)
{
    public const string Code = "device.safety_sensor_unreachable";

    internal static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    private const string DeviceIdParameter = "deviceId";

    private const string FixHint = "Check its battery or power, and the plugin it belongs to. "
        + "The alert clears when the sensor answers again.";

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> unreachableSince = new();

    private static AlertKindDefinition Kind => AlertKindCatalog.All[Code];

    public void Reset() => unreachableSince.Clear();

    public async Task RunAsync(IAlertRegistry alerts, CancellationToken cancellationToken)
    {
        if (devices.TryGet() is not { } deviceState || openAlerts.TryGet() is not { } alertState || plugins.TryGet() is not { } pluginState)
        {
            return;
        }

        var sensors = deviceState.Devices.Values
            .Where(device => device.RetiredAtUtc is null
                && SafetySensorTypes.Contains(device.DeviceType)
                && CountsForAlert(device.Sources, pluginState.Instances))
            .ToDictionary(device => device.Id);
        var seen = await views.GetAsync(sensors.Keys.ToArray(), cancellationToken).ConfigureAwait(false);

        var open = OpenByDevice(alertState);
        await ForgetGoneSensorsAsync(alerts, sensors, open, cancellationToken).ConfigureAwait(false);

        foreach (var device in sensors.Values)
        {
            if (seen.TryGetValue(device.Id, out var view))
            {
                await ReviewAsync(alerts, device, view.Availability, open.GetValueOrDefault(device.Id), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static Dictionary<Guid, OpenAlertRef> OpenByDevice(OpenAlertState alertState)
    {
        var open = new Dictionary<Guid, OpenAlertRef>();
        foreach (var alert in alertState.Open([Code]))
        {
            if (alert.Parameters.TryGetValue(DeviceIdParameter, out var value) && Guid.TryParse(value, out var deviceId))
            {
                open[deviceId] = alert;
            }
        }

        return open;
    }

    private async Task ForgetGoneSensorsAsync(
        IAlertRegistry alerts,
        Dictionary<Guid, DeviceRecord> sensors,
        Dictionary<Guid, OpenAlertRef> open,
        CancellationToken cancellationToken)
    {
        foreach (var deviceId in unreachableSince.Keys.Where(id => !sensors.ContainsKey(id)))
        {
            unreachableSince.TryRemove(deviceId, out _);
        }

        foreach (var alert in open.Where(pair => !sensors.ContainsKey(pair.Key)).Select(pair => pair.Value))
        {
            await alerts.ClearAsync(alert.Fingerprint, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReviewAsync(
        IAlertRegistry alerts,
        DeviceRecord device,
        DeviceAvailability availability,
        OpenAlertRef? standing,
        CancellationToken cancellationToken)
    {
        if (availability != DeviceAvailability.Offline)
        {
            unreachableSince.TryRemove(device.Id, out _);
            if (standing is not null)
            {
                await alerts.ClearAsync(standing.Fingerprint, clock.UtcNow, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var since = unreachableSince.GetOrAdd(device.Id, clock.UtcNow);
        if (standing is not null || clock.UtcNow - since >= Grace)
        {
            await RaiseAsync(alerts, device, standing, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool CountsForAlert(ImmutableArray<SourceRecord> sources, PluginInstanceState instances) =>
        sources.Any(source => instances.KeyState(source.PluginInstanceId).IsEnabled);

    private async Task RaiseAsync(
        IAlertRegistry alerts, DeviceRecord device, OpenAlertRef? standing, CancellationToken cancellationToken)
    {
        var message = AlertMessages.Fill(Kind.MessageTemplate, new Dictionary<string, string>
        {
            ["device"] = device.FriendlyName,
            ["room"] = device.RoomName is { } room ? $" ({room})" : string.Empty,
            ["danger"] = string.Equals(device.DeviceType, DeviceTypes.GasDetector, StringComparison.OrdinalIgnoreCase)
                ? "gas"
                : "smoke or carbon monoxide",
        });
        if (standing?.Says(message, null) == true)
        {
            return;
        }

        var fingerprint = AlertFingerprint.Create(Kind, new Dictionary<string, string?> { [DeviceIdParameter] = device.Id.ToString("D") });
        await alerts.RaiseAsync(new AlertRaiseRequest(fingerprint, Kind.Severity!.Value,
            new AlertPayload(message, FixHint, null, Kind.DocumentationPath, null), clock.UtcNow),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
