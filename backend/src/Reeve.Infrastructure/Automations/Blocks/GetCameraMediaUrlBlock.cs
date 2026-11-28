using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Blocks;

public sealed class GetCameraMediaUrlBlockException(string message) : Exception(message);

public sealed class GetCameraMediaUrlBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        var deviceId = ResolveDeviceId(inputs);
        var eventId = ResolveEventId(inputs);

        var access = context.Services.GetRequiredService<ICameraMediaAccess>();
        var route = await access.ResolveAsync(context.UserId, deviceId, cancellationToken);
        if (route is null)
        {
            throw new GetCameraMediaUrlBlockException(
                $"Device '{deviceId}' is not a camera with an active source.");
        }

        var origins = context.Services.GetRequiredService<ICameraMediaOriginResolver>();
        var origin = await origins.ResolveAsync(route.PluginInstanceId, route.ExternalId, cancellationToken);

        var prefix = $"{ResolveBaseUrl(context)}/api/devices/{deviceId}/camera/events/{eventId}";

        return new Dictionary<string, object?>
        {
            ["SnapshotUrl"] = ComposeLink(
                origin, media => media.ResolveEventSnapshotUri(eventId), $"{prefix}/snapshot.jpg", context),
            ["ClipUrl"] = ComposeLink(
                origin, media => media.ResolveEventClipUri(eventId), $"{prefix}/clip.mp4", context),
        };
    }

    private static string? ComposeLink(
        CameraMediaOrigin? origin,
        Func<CameraMediaOrigin, Uri?> resolveUpstream,
        string link,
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
            if (resolveUpstream(origin) is null)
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

        return link;
    }

    private static string ResolveBaseUrl(WorkflowBlockContext context)
    {
        var configured = context.Services
            .GetRequiredService<IOptions<ApplicationOptions>>().Value.BaseUrl;

        if (string.IsNullOrWhiteSpace(configured))
        {
            context.Logger.LogWarning(
                "Application:BaseUrl is not configured; camera media links will be backend-relative.");
            return string.Empty;
        }

        return configured.TrimEnd('/');
    }

    private static Guid ResolveDeviceId(IReadOnlyDictionary<string, object?> inputs) =>
        CameraBlockInputs.TryResolveDeviceId(inputs, out var deviceId, out var error)
            ? deviceId
            : throw new GetCameraMediaUrlBlockException(error!);

    private static string ResolveEventId(IReadOnlyDictionary<string, object?> inputs) =>
        CameraBlockInputs.TryResolveEventId(inputs, out var eventId, out var error)
            ? eventId
            : throw new GetCameraMediaUrlBlockException(error!);
}

public sealed class GetCameraMediaUrlBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "GetCameraMediaUrl";
    public string DisplayName => "Get Camera Media URL";
    public string Description =>
        "Builds links to the snapshot and clip the camera kept for one detection. Either link is empty " +
        "when this camera keeps no such recording AND when the camera workload is down or its plugin " +
        "declared a bad template, so an empty link is not proof there was nothing to see. The node fails " +
        "when the device is not a camera you may view or the event id is missing. The files live on the " +
        "camera plugin's own retention, so a link stops working once that expires, and it opens only in a " +
        "client that is signed in — a browser, or the app, which authenticates the same way. A bearer-only " +
        "client and a browser with no session cannot open it.";
    public string Category => "Devices";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new BlockPortDefinition("Device", "Camera", ReevePorts.Device, true),
        new BlockPortDefinition("EventId", "Event id (from the camera trigger)", PortValueType.String, false)
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new BlockPortDefinition(
            "SnapshotUrl", "Snapshot URL (null when unavailable)", PortValueType.Of("String?"), false),
        new BlockPortDefinition(
            "ClipUrl", "Clip URL (null when unavailable)", PortValueType.Of("String?"), false)
    ];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new BlockConfigFieldDefinition("Device", "Camera", ConfigFieldType.String, Required: false,
            Description: "The camera to build the links for (overridden by a wired Device input)."),
        new BlockConfigFieldDefinition("EventId", "Event id", ConfigFieldType.String, Required: false,
            Description: "Usually wired from ${trigger.eventId}; type one here only to try the block out.")
    ];

    public bool IsIdempotent => true;

    public IWorkflowBlockPlugin Create() => new GetCameraMediaUrlBlock();
}
