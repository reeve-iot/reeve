using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class DeviceEventTriggerPlugin(
    IDeviceEventFeed eventFeed,
    IReadOnlyDictionary<string, string> config,
    ILogger<DeviceEventTriggerPlugin>? logger = null) : ITriggerPlugin
{
    private TriggerContext? _context;
    private Guid _deviceId;
    private string? _eventType;
    private int? _buttonIndex;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _deviceId = Guid.Parse(config["deviceId"]);
        _eventType = config.GetValueOrDefault("eventType");
        if (config.TryGetValue("buttonIndex", out var biStr) && int.TryParse(biStr, out var bi))
        {
            _buttonIndex = bi;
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
        if (snapshot.LogicalDeviceId != _deviceId)
        {
            return;
        }

        if (_eventType is not null && !string.Equals(snapshot.EventType, _eventType, StringComparison.Ordinal))
        {
            return;
        }

        if (_buttonIndex.HasValue && snapshot.Payload.ButtonIndex.HasValue
            && snapshot.Payload.ButtonIndex.Value != _buttonIndex.Value)
        {
            return;
        }

        if (logger is not null)
        {
            LogDeviceEventFiring(logger, _context?.OwnerId, snapshot.EventType, snapshot.LogicalDeviceId);
        }

        if (_context is not null)
        {
            await _context.FireAsync(
                FireDedupKey.ForEventFire(snapshot), BuildPayload(snapshot), cancellationToken);
        }
    }

    private static Dictionary<string, object?> BuildPayload(DeviceEventSnapshot snapshot) => new(StringComparer.Ordinal)
    {
        ["deviceId"] = snapshot.LogicalDeviceId.ToString(),
        ["eventType"] = snapshot.EventType,
        ["eventId"] = snapshot.EventId,
        ["buttonIndex"] = snapshot.Payload.ButtonIndex,
        ["clickCount"] = snapshot.Payload.ClickCount,
        ["sceneId"] = snapshot.Payload.SceneId,
    };

    public ValueTask DisposeAsync()
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "DeviceEvent trigger {OwnerId}: firing on {EventType} from device {DeviceId}.")]
    private static partial void LogDeviceEventFiring(ILogger logger, Guid? ownerId, string eventType, Guid deviceId);
}

public sealed class DeviceEventTriggerPluginFactory(
    IDeviceEventFeed eventFeed,
    ILogger<DeviceEventTriggerPlugin>? logger = null) : ITriggerPluginFactory
{
    private const string StringFieldType = "String";

    public string TriggerTypeId => "DeviceEvent";
    public string DisplayName => "Device Event Trigger";
    public string Description => "Triggers when a scene controller or button device emits a stateless event (click, hold, scene activation).";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("deviceId", "Device ID", PluginConfigFieldType.Text, true, false, null, "The unique ID of the scene controller or button device to observe."),
        new PluginConfigField("eventType", "Event Type", PluginConfigFieldType.Text, false, false, null, "The event type token (e.g. 'button.singleClick', 'button.hold', 'sceneController.scene'). Leave empty to fire on any event from this device."),
        new PluginConfigField("buttonIndex", "Button Index", PluginConfigFieldType.Text, false, false, null, "Optional 0-based button index filter. Leave empty to fire on any button."),
    };

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema =>
    [
        new("deviceId", StringFieldType, "The logical device that emitted the event."),
        new("eventType", StringFieldType, "The event token, e.g. button.singleClick or sceneController.scene."),
        new("eventId", StringFieldType, "The producer's identifier for this event, when it reports one."),
        new("buttonIndex", "Number", "0-based button index on a multi-button device."),
        new("clickCount", "Number", "Number of clicks in the gesture, when the device reports one."),
        new("sceneId", StringFieldType, "Scene identifier for a sceneController.scene event."),
    ];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
        new DeviceEventTriggerPlugin(eventFeed, config, logger);
}
