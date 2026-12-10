using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class CameraSoundDetectedTriggerPlugin(
    IDeviceEventFeed eventFeed,
    IReadOnlyDictionary<string, string> config,
    ICooldownGate cooldownGate,
    ILogger<CameraSoundDetectedTriggerPlugin>? logger = null) : ITriggerPlugin
{
    private TriggerContext? _context;
    private Guid _deviceId;
    private Guid? _triggerId;
    private IReadOnlySet<string> _soundClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private TimeSpan _cooldown;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        _deviceId = Guid.Parse(config["deviceId"]);
        _triggerId = Guid.TryParse(config.GetValueOrDefault(TriggerSyncRunner.ReservedTriggerIdKey), out var row)
            ? row
            : null;
        _soundClasses = SoundClassList.Parse(config.GetValueOrDefault("soundClass"));

        _cooldown = int.TryParse(
            config.GetValueOrDefault("cooldownSeconds"),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.Zero;

        if (_cooldown > TimeSpan.Zero && _triggerId is null)
        {
            logger?.LogWarning(
                "Camera sound trigger on device {DeviceId} asks for a {CooldownSeconds}s cooldown but the host "
                + "delivered no usable trigger id, so there is no key to claim: the cooldown is off for this "
                + "trigger and every sound will fire.",
                _deviceId, _cooldown.TotalSeconds);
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

        if (!string.Equals(snapshot.EventType, DeviceEventTypeTokens.CameraSoundDetected, StringComparison.Ordinal))
        {
            return;
        }

        var payload = snapshot.Payload;

        if (_soundClasses.Count > 0
            && (SoundClassList.Normalise(payload.SoundClass) is not { } heard || !_soundClasses.Contains(heard)))
        {
            return;
        }

        if (_context is null)
        {
            return;
        }

        if (!await TryClaimAsync(payload, cancellationToken))
        {
            if (logger is not null)
            {
                LogSoundFireInsideCooldown(logger, _triggerId, payload.SoundClass, _deviceId);
            }
            return;
        }

        if (logger is not null)
        {
            LogSoundFiring(logger, _triggerId, payload.SoundClass, _deviceId);
        }

        await _context.FireAsync(FireDedupKey.ForEventFire(snapshot), BuildEnvelope(snapshot), cancellationToken);
    }

    private static Dictionary<string, object?> BuildEnvelope(DeviceEventSnapshot snapshot)
        => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["deviceId"] = snapshot.LogicalDeviceId.ToString(),
            ["eventType"] = snapshot.EventType,
            ["eventId"] = snapshot.Payload.EventId,
            ["soundClass"] = snapshot.Payload.SoundClass,
        };

    private Task<bool> TryClaimAsync(DeviceEventPayload payload, CancellationToken cancellationToken)
    {
        if (_cooldown <= TimeSpan.Zero || _triggerId is not { } triggerId)
        {
            return Task.FromResult(true);
        }

        var key = CooldownKey.ForCameraSound(triggerId, _deviceId, payload.SoundClass);
        return cooldownGate.TryClaimAsync(key, _cooldown, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        eventFeed.Unsubscribe(OnEventAsync);
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera sound trigger {TriggerId}: {SoundClass} on device {DeviceId} falls inside the cooldown window; not firing.")]
    private static partial void LogSoundFireInsideCooldown(ILogger logger, Guid? triggerId, string? soundClass, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Camera sound trigger {TriggerId}: firing on {SoundClass} from device {DeviceId}.")]
    private static partial void LogSoundFiring(ILogger logger, Guid? triggerId, string? soundClass, Guid deviceId);
}

public static class SoundClassList
{
    private static readonly char[] EntrySeparators = [',', '\n'];

    public static IReadOnlySet<string> Parse(string? configured)
    {
        var classes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return classes;
        }

        foreach (var entry in configured.Split(EntrySeparators))
        {
            if (Normalise(entry) is { } name)
            {
                classes.Add(name);
            }
        }

        return classes;
    }

    public static string? Normalise(string? soundClass)
        => string.IsNullOrWhiteSpace(soundClass) ? null : soundClass.Trim();
}

public sealed class CameraSoundDetectedTriggerPluginFactory(
    IDeviceEventFeed eventFeed,
    ICooldownGate cooldownGate,
    ILogger<CameraSoundDetectedTriggerPlugin>? logger = null) : ITriggerPluginFactory
{
    private const string StringFieldType = "String";

    public string TriggerTypeId => "CameraSoundDetected";
    public string DisplayName => "Camera — sound detected";

    public string Description =>
        "Fires when a camera hears a sound it can name — a baby crying, a dog barking, a smoke alarm. Bind it "
        + "to one camera and list the sounds to react to. Any camera that classifies audio drives it; one "
        + "that cannot simply never fires.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField(
            "deviceId", "Camera", PluginConfigFieldType.Text, true, false, null,
            "The camera whose microphone starts this automation. One trigger watches one camera — for two "
            + "rooms, use two automations, or bind two triggers to one workflow and branch on "
            + "${trigger.deviceId}."),
        new PluginConfigField(
            "soundClass", "What was heard", PluginConfigFieldType.Text, false, false, null,
            "The sounds to react to, as the camera names them — for example crying, bark or fire_alarm. "
            + "Separate several with commas; each is matched ignoring case. A sound the camera reports "
            + "without a name never matches. Leave empty to fire on every sound the camera hears."),
        new PluginConfigField(
            "cooldownSeconds", "Minimum interval between fires", PluginConfigFieldType.Integer, false, false, null,
            "After a fire, further reports of the same sound on this camera are ignored for this many seconds "
            + "— a crying fit sends one notification, not twenty. A different sound has its own interval. "
            + "Counted across the whole installation, and it survives an edit of this trigger and a restart. "
            + "Leave empty or 0 for no interval."),
    };

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema => new[]
    {
        new TriggerPayloadField("deviceId", StringFieldType, "The camera that heard it."),
        new TriggerPayloadField("eventType", StringFieldType, "Always camera.soundDetected."),
        new TriggerPayloadField(
            "eventId", StringFieldType,
            "The camera's own id for this sound event. Empty when the camera reports no id."),
        new TriggerPayloadField(
            "soundClass", StringFieldType,
            "What was heard, exactly as the camera named it — crying, bark, fire_alarm, …"),
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
        => new CameraSoundDetectedTriggerPlugin(eventFeed, config, cooldownGate, logger);
}
