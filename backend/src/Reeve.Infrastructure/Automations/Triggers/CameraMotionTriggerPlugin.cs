using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class CameraMotionTriggerPlugin(
    IDeviceEventFeed eventFeed,
    IReadOnlyDictionary<string, string> config,
    ICooldownGate cooldownGate,
    ILogger<CameraMotionTriggerPlugin>? logger = null) : ITriggerPlugin
{
    internal static readonly TimeSpan StretchClaimWindow = TimeSpan.FromHours(1);

    private TriggerContext? _context;
    private Guid _deviceId;
    private Guid? _triggerId;
    private string _eventType = DeviceEventTypeTokens.CameraMotionStarted;
    private string _edge = CameraMotionEdge.Started;
    private TimeSpan _cooldown;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _deviceId = Guid.Parse(config["deviceId"]);
        _triggerId = Guid.TryParse(config.GetValueOrDefault(TriggerSyncRunner.ReservedTriggerIdKey), out var row)
            ? row
            : null;

        var configuredEdge = config.GetValueOrDefault("edge");
        if (CameraMotionEdge.IsStopped(configuredEdge))
        {
            _edge = CameraMotionEdge.Stopped;
            _eventType = DeviceEventTypeTokens.CameraMotionStopped;
        }
        else if (!string.IsNullOrWhiteSpace(configuredEdge) && !CameraMotionEdge.IsStarted(configuredEdge))
        {
            logger?.LogWarning(
                "Camera motion trigger on device {DeviceId} has the unknown edge '{Edge}'; it fires when motion "
                + "starts, as if the edge were empty.",
                _deviceId, configuredEdge);
        }

        _cooldown = int.TryParse(
            config.GetValueOrDefault("cooldownSeconds"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.Zero;

        if (_triggerId is null)
        {
            logger?.LogWarning(
                "Camera motion trigger on device {DeviceId} received no usable trigger id from the host, so "
                + "there is no key to claim: the cooldown is off and a re-published edge fires again.",
                _deviceId);
        }

        eventFeed.Subscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return Task.CompletedTask;
    }

    private async Task OnEventAsync(DeviceEventSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.LogicalDeviceId != _deviceId
            || !string.Equals(snapshot.EventType, _eventType, StringComparison.Ordinal)
            || _context is null)
        {
            return;
        }

        var stretchId = snapshot.Payload.EventId;
        if (!await TryClaimAsync(stretchId, cancellationToken))
        {
            if (logger is not null)
            {
                LogMotionFireSuppressed(logger, _triggerId, _edge, stretchId, _deviceId);
            }
            return;
        }

        await _context.FireAsync(FireDedupKey.ForEventFire(snapshot), BuildEnvelope(snapshot, _edge), cancellationToken);
    }

    private static Dictionary<string, object?> BuildEnvelope(DeviceEventSnapshot snapshot, string edge)
        => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["deviceId"] = snapshot.LogicalDeviceId.ToString(),
            ["eventType"] = snapshot.EventType,
            ["eventId"] = snapshot.Payload.EventId,
            ["stretchId"] = snapshot.Payload.EventId,
            ["edge"] = edge,
        };

    private async Task<bool> TryClaimAsync(string? stretchId, CancellationToken cancellationToken)
    {
        if (_triggerId is not { } triggerId)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(stretchId)
            && !await cooldownGate.TryClaimAsync(
                CooldownKey.ForCameraMotionStretch(triggerId, _deviceId, stretchId, _edge),
                StretchClaimWindow,
                cancellationToken))
        {
            return false;
        }

        return _cooldown <= TimeSpan.Zero
            || await cooldownGate.TryClaimAsync(
                CooldownKey.ForCameraMotionCooldown(triggerId, _deviceId), _cooldown, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera motion trigger {TriggerId}: {Edge} of stretch {StretchId} on device {DeviceId} was already fired or is inside the cooldown; not firing.")]
    private static partial void LogMotionFireSuppressed(ILogger logger, Guid? triggerId, string edge, string? stretchId, Guid deviceId);
}

public static class CameraMotionEdge
{
    public const string Started = "started";
    public const string Stopped = "stopped";

    public static bool IsStarted(string? edge) => string.Equals(edge?.Trim(), Started, StringComparison.OrdinalIgnoreCase);

    public static bool IsStopped(string? edge) => string.Equals(edge?.Trim(), Stopped, StringComparison.OrdinalIgnoreCase);
}

public sealed class CameraMotionTriggerPluginFactory(
    IDeviceEventFeed eventFeed,
    ICooldownGate cooldownGate,
    ILogger<CameraMotionTriggerPlugin>? logger = null) : ITriggerPluginFactory
{
    private const string StringFieldType = "String";

    public string TriggerTypeId => "CameraMotion";
    public string DisplayName => "Camera — motion";

    public string Description =>
        "Fires when motion starts or stops on a camera, whichever of its sources saw it. Bind it to one camera "
        + "and pick the edge. Each stretch of motion has one start and one stop, however long it lasts.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField(
            "deviceId", "Camera", PluginConfigFieldType.Text, true, false, null,
            "The camera whose motion starts this automation. One trigger watches one camera — for two rooms, "
            + "use two automations, or bind two triggers to one workflow and branch on ${trigger.deviceId}."),
        new PluginConfigField(
            "edge", "When", PluginConfigFieldType.Text, false, false, CameraMotionEdge.Started,
            "started fires when motion begins, stopped when it has ended — no source has seen movement for a "
            + "few seconds. Use two triggers to react to both, and pair them with ${trigger.stretchId}."),
        new PluginConfigField(
            "cooldownSeconds", "Minimum interval between fires", PluginConfigFieldType.Integer, false, false, null,
            "After a fire, further fires of this trigger on this camera are ignored for this many seconds. "
            + "Counted across the whole installation, and it survives an edit of this trigger and a restart. "
            + "Leave empty or 0 for no interval."),
    };

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => new[]
    {
        new TriggerPayloadField("deviceId", StringFieldType, "The camera that saw the motion."),
        new TriggerPayloadField("eventType", StringFieldType, "camera.motionStarted or camera.motionStopped."),
        new TriggerPayloadField("eventId", StringFieldType, "The stretch id; the same as stretchId."),
        new TriggerPayloadField(
            "stretchId", StringFieldType,
            "Identifies one stretch of motion. The start and the stop of a stretch carry the same id, so a "
            + "workflow can pair them."),
        new TriggerPayloadField("edge", StringFieldType, "started or stopped, as this trigger is configured."),
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        => new CameraMotionTriggerPlugin(eventFeed, config, cooldownGate, logger);
}
