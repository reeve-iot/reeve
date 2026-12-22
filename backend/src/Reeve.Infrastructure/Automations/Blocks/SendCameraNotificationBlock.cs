using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Automations;
using Reeve.Contracts.Automations;
using Reeve.Infrastructure.Cameras;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class SendCameraNotificationBlockException(string message) : Exception(message);

public sealed class SendCameraNotificationBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var title = RequireText(inputs, "Title");
        var message = RequireText(inputs, "Message");
        var level = ResolveLevel(inputs);

        var deviceId = ResolveDeviceId(inputs);
        var eventId = ResolveEventId(inputs);
        var kind = ResolveMediaKind(inputs);

        var access = context.Services.GetRequiredService<ICameraMediaAccess>();
        var route = await access.ResolveAsync(context.UserId, deviceId, cancellationToken);
        if (route is null)
        {
            throw new SendCameraNotificationBlockException(
                $"Device '{deviceId}' is not a camera with an active source.");
        }

        var origins = context.Services.GetRequiredService<ICameraMediaOriginResolver>();
        var origin = await origins.ResolveAsync(route.PluginInstanceId, route.ExternalId, cancellationToken);

        var notifications = context.Services.GetRequiredService<IAutomationNotificationService>();
        await notifications.SendNotificationAsync(
            context.UserId, title, message, level,
            ResolveMediaReference(origin, deviceId, eventId, kind, context), cancellationToken);

        return new Dictionary<string, object?>();
    }

    private static CameraNotificationMedia? ResolveMediaReference(
        CameraMediaOrigin? origin,
        Guid deviceId,
        string eventId,
        CameraNotificationMediaKind kind,
        WorkflowBlockContext context)
    {
        if (origin is null)
        {
            context.Logger.LogWarning(
                "No camera media origin for this detection; the plugin is not running or serves no media.");
            return null;
        }

        try
        {
            var upstream = kind == CameraNotificationMediaKind.Clip
                ? origin.ResolveEventClipUri(eventId)
                : origin.ResolveEventSnapshotUri(eventId);

            if (upstream is null)
            {
                return null;
            }
        }
        catch (InvalidCameraMediaOriginException exception)
        {
            context.Logger.LogWarning(
                exception, "A camera declared an event media template that cannot be composed into a path.");
            return null;
        }

        return new CameraNotificationMedia(deviceId, eventId, kind);
    }

    private static CameraNotificationMediaKind ResolveMediaKind(IReadOnlyDictionary<string, object?> inputs)
    {
        if (!inputs.TryGetValue("Media", out var value) || value is null)
        {
            return CameraNotificationMediaKind.Snapshot;
        }

        if (value is string text)
        {
            var trimmed = text.Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, "snapshot", StringComparison.OrdinalIgnoreCase))
            {
                return CameraNotificationMediaKind.Snapshot;
            }

            if (string.Equals(trimmed, "clip", StringComparison.OrdinalIgnoreCase))
            {
                return CameraNotificationMediaKind.Clip;
            }
        }

        throw new SendCameraNotificationBlockException("Input 'Media' must be 'snapshot' or 'clip'.");
    }

    private static string ResolveLevel(IReadOnlyDictionary<string, object?> inputs) =>
        inputs.TryGetValue("Level", out var value) && value is string text && text.Trim().Length > 0
            ? text
            : "info";

    private static string RequireText(IReadOnlyDictionary<string, object?> inputs, string name)
    {
        if (!inputs.TryGetValue(name, out var value) || value is not string || ((string)value).Trim().Length == 0)
        {
            throw new SendCameraNotificationBlockException($"{name} is required.");
        }

        return (string)value;
    }

    private static Guid ResolveDeviceId(IReadOnlyDictionary<string, object?> inputs) =>
        CameraBlockInputs.TryResolveDeviceId(inputs, out var deviceId, out var error)
            ? deviceId
            : throw new SendCameraNotificationBlockException(error!);

    private static string ResolveEventId(IReadOnlyDictionary<string, object?> inputs) =>
        CameraBlockInputs.TryResolveEventId(inputs, out var eventId, out var error)
            ? eventId
            : throw new SendCameraNotificationBlockException(error!);
}

public sealed class SendCameraNotificationBlockFactory : IWorkflowBlockFactory
{
    private const string MediaField = "Media";
    private const string MessageField = "Message";
    private const string TitleField = "Title";

    public string BlockTypeId => "SendCameraNotification";
    public string DisplayName => "Send Camera Notification";

    public string Description =>
        "Notifies the automation's owner about one camera detection, carrying the device, the event and the media " +
        "kind as fields. The web app shows the picture or clip; the Android app and the notification channels get the " +
        "text only. The step succeeds once the notification is accepted for delivery, like Send Notification. It fails " +
        "when Title, Message or Device is missing or blank, when the event id is missing or malformed, when Media is " +
        "anything other than snapshot or clip, when the notification cannot be stored, and when the " +
        "device is not a camera with an active source; a camera you may not view fails with the usual access error. " +
        "The fields are attached whenever this camera's plugin declares it can serve that kind of media, which is " +
        "not proof the file still exists — the plugin's own retention may already have removed it.";

    public string Category => "Communication";
    public bool IsIdempotent => false;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition(TitleField, TitleField, PortValueType.String, true),
        new BlockPortDefinition(MessageField, MessageField, PortValueType.String, true),
        new BlockPortDefinition("Level", "Level (info, warning, error)", PortValueType.String, false),
        new BlockPortDefinition("Device", "Camera", ReevePorts.Device, true),
        new BlockPortDefinition("EventId", "Event id (from the camera trigger)", PortValueType.String, false),
        new BlockPortDefinition(MediaField, MediaField, PortValueType.String, false,
            AllowedValues: ["snapshot", "clip"])
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition(TitleField, TitleField, ConfigFieldType.String, Required: false,
            Description: "The notification title. Type it here, or wire it from an upstream block's output."),
        new BlockConfigFieldDefinition(MessageField, MessageField, ConfigFieldType.String, Required: false,
            Description: "The notification body."),
        new BlockConfigFieldDefinition("Level", "Level", ConfigFieldType.String, Required: false, DefaultValue: "info",
            Description: "Severity: info, warning or error. Defaults to info when left blank."),
        new BlockConfigFieldDefinition("Device", "Camera", ConfigFieldType.String, Required: false,
            Description: "The camera the detection belongs to (overridden by a wired Device input)."),
        new BlockConfigFieldDefinition("EventId", "Event id", ConfigFieldType.String, Required: false,
            Description: "Usually wired from ${trigger.eventId}; type one here only to try the block out."),
        new BlockConfigFieldDefinition(MediaField, MediaField, ConfigFieldType.String, Required: false,
            DefaultValue: "snapshot",
            Description: "Which file to show: snapshot or clip. Blank means snapshot; anything else fails the node.")
    ];

    public IWorkflowBlockPlugin Create() => new SendCameraNotificationBlock();
}
