using Reeve.Application.Cameras;
using Reeve.Application.Cameras.MediaPlane;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Cameras;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.Controllers;

/// <summary>The camera's picture, proxied: the client learns our routes and never the workload's. The
/// session cookie it already holds is the only credential involved.</summary>
[ApiController]
[Route("api/devices/{id:guid}/camera")]
[Authorize(Policy = AuthorizationPolicies.AccessToken)]
[SessionCookieOnly]
public sealed class CameraMediaController(
    ICameraMediaAccess access,
    ICameraMediaOriginResolver origins,
    ICameraViewerSlotGate slots,
    CameraProxyClient proxy,
    ICameraWebRtcSessionOpener webRtc,
    ILoggerFactory loggerFactory,
    IOptions<CameraMediaOptions> options,
    ICameraTransportObstacles obstacles,
    TimeProvider clock,
    IViewerIceServers viewerIceServers,
    Reeve.Api.Hubs.CredentialConnectionRegistry streams) : ReeveControllerBase
{
    [HttpGet("stream-info")]
    [ProducesResponseType<CameraStreamInfoResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetStreamInfo(Guid id, CancellationToken cancellationToken)
        => WithRouteAsync(id, async route =>
        {
            var origin = await origins.ResolveAsync(
                route.PluginInstanceId, route.ExternalId, cancellationToken);
            var negotiates = await NegotiatesAsync(route, cancellationToken);

            if (origin is null && !negotiates)
            {
                return await NothingToOfferAsync(route, cancellationToken);
            }

            var proxied = origin?.SupportsMse == true;
            return Ok(new CameraStreamInfoResponse(
                Snapshot: origin?.SupportsSnapshot == true ? $"/api/devices/{id}/camera/snapshot" : null,
                Mse: proxied ? $"/api/devices/{id}/camera/stream.mp4" : null,
                MaxViewers: options.Value.MaxViewers,
                Socket: proxied ? $"/api/devices/{id}/camera/stream.ws" : null,
                WebRtc: negotiates ? $"/api/devices/{id}/camera/webrtc.ws" : null));
        }, cancellationToken);

    /// <summary>The signalling socket: SDP and ICE between the viewer and its peer, relayed. No media
    /// crosses it, and it takes a viewer slot, because one viewer is one viewer on any transport.</summary>
    [HttpGet("webrtc.ws")]
    [DisableRateLimiting]
    [ProducesResponseType(StatusCodes.Status101SwitchingProtocols)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> GetWebRtcSocket(Guid id, CancellationToken cancellationToken)
        => WithRouteAsync(id, async route =>
        {
            if (!TryGetCurrentUserId(out var viewerUserId))
            {
                return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid session"));
            }

            if (!await NegotiatesAsync(route, cancellationToken))
            {
                return NotFound(CreateProblem(
                    StatusCodes.Status404NotFound, "This camera negotiates no stream"));
            }

            if (!HttpContext.WebSockets.IsWebSocketRequest)
            {
                return BadRequest(CreateProblem(
                    StatusCodes.Status400BadRequest, "This route accepts WebSocket connections only"));
            }

            var slotToken = Guid.NewGuid().ToString("N");
            if (!await slots.TryAcquireAsync(id, slotToken, options.Value.MaxViewers, cancellationToken))
            {
                throw new CameraViewerLimitExceededException(id);
            }

            return Revocable(route, viewerUserId, new CameraWebRtcSocketResult(
                route,
                new CameraWebRtcSessionOptions(),
                webRtc,
                new CameraViewerSlot(
                    () => slots.RenewAsync(id, slotToken, options.Value.MaxViewers),
                    () => slots.ReleaseAsync(id, slotToken),
                    slots.RenewInterval, clock),
                loggerFactory.CreateLogger<CameraWebRtcSocketResult>(),
                viewerIceServers,
                viewerUserId,
                id));
        }, cancellationToken);

    private RevocableCameraStreamResult Revocable(CameraMediaRoute route, IActionResult stream)
        => Revocable(route, TryGetCurrentUserId(out var viewerUserId) ? viewerUserId : Guid.Empty, stream);

    private RevocableCameraStreamResult Revocable(CameraMediaRoute route, Guid viewerUserId, IActionResult stream)
        => new RevocableCameraStreamResult(stream, streams, viewerUserId, route.ViewEndsAtUtc, clock);

    private Task<bool> NegotiatesAsync(CameraMediaRoute route, CancellationToken cancellationToken)
        => webRtc.CanNegotiateAsync(route.PluginInstanceId, route.ExternalId, cancellationToken);

    [HttpGet("snapshot")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetSnapshot(Guid id, CancellationToken cancellationToken)
        => WithRouteAsync(id, route => route.StillWithheldBy is { } withheld
            ? Task.FromResult<IActionResult>(Withheld(withheld))
            : WithOriginAsync(route, async origin =>
            {
                var uri = origin.ResolveSnapshotUri();
                return uri is null
                    ? NotFound(CreateProblem(StatusCodes.Status404NotFound, "This camera has no snapshot"))
                    : new CameraStreamResult(await proxy.OpenAsync(
                        uri, origin.Headers, cancellationToken, options.Value.SnapshotTimeout), CameraMediaKind.Image);
            }, cancellationToken), cancellationToken);

    /// <summary>The still frame kept for ONE detection, addressed by the event id from the camera
    /// trigger's workflow envelope. Reeve stores no copy — the picture lives on the plugin's own retention.</summary>
    [HttpGet("events/{eventId}/snapshot.jpg")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetEventSnapshot(Guid id, string eventId, CancellationToken cancellationToken)
        => WithEventMediaAsync(
            id, eventId, (origin, validated) => origin.ResolveEventSnapshotUri(validated),
            "This camera keeps no snapshot for a detection",
            options.Value.SnapshotTimeout,
            CameraMediaKind.Image,
            cancellationToken);

    /// <summary>The recorded clip for the same detection, on the same terms.</summary>
    [HttpGet("events/{eventId}/clip.mp4")]
    [DisableRateLimiting]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> GetEventClip(Guid id, string eventId, CancellationToken cancellationToken)
        => WithEventMediaAsync(
            id, eventId, (origin, validated) => origin.ResolveEventClipUri(validated),
            "This camera keeps no clip for a detection",
            options.Value.EventClipTimeout,
            CameraMediaKind.Video,
            cancellationToken);

    /// <summary>The only long-lived transport, and the only one that takes a viewer slot. No HLS sibling —
    /// see docs/architecture/camera-media.md.</summary>
    [HttpGet("stream.mp4")]
    [DisableRateLimiting]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> GetMseStream(Guid id, CancellationToken cancellationToken)
        => WithRouteAsync(id, route => WithOriginAsync(route, async origin =>
        {
            var uri = origin.ResolveMseUri();
            if (uri is null)
            {
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, "This camera has no such stream"));
            }

            var slotToken = Guid.NewGuid().ToString("N");
            if (!await slots.TryAcquireAsync(id, slotToken, options.Value.MaxViewers, cancellationToken))
            {
                throw new CameraViewerLimitExceededException(id);
            }

            try
            {
                var upstream = await proxy.OpenAsync(uri, origin.Headers, cancellationToken);
                return Revocable(route, new CameraStreamResult(upstream, CameraMediaKind.Video, new CameraViewerSlot(
                    () => slots.RenewAsync(id, slotToken, options.Value.MaxViewers),
                    () => slots.ReleaseAsync(id, slotToken),
                    slots.RenewInterval, clock), endsOnShutdown: true));
            }
            catch
            {
                await slots.ReleaseAsync(id, slotToken);
                throw;
            }
        }, cancellationToken), cancellationToken);

    /// <summary>Answers the one question a failed transport needs answered — is there a viewer slot? —
    /// without opening a stream. MVC routes no HEAD to a GET action, so this route has to exist.</summary>
    [HttpHead("stream.mp4")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> HeadMseStream(Guid id, CancellationToken cancellationToken)
        => WithOriginAsync(id, async origin =>
        {
            Response.Headers.CacheControl = "no-store";
            Response.Headers.Pragma = "no-cache";

            if (origin.ResolveMseUri() is null)
            {
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, "This camera has no such stream"));
            }

            var slotToken = Guid.NewGuid().ToString("N");
            if (!await slots.TryAcquireAsync(id, slotToken, options.Value.MaxViewers, cancellationToken))
            {
                throw new CameraViewerLimitExceededException(id);
            }

            await slots.ReleaseAsync(id, slotToken);
            return Ok();
        }, cancellationToken);

    /// <summary>The same fMP4 the stream route serves, over a socket the client can steer. One viewer
    /// is one viewer whichever transport carries the picture, so it takes a slot on the same budget.</summary>
    [HttpGet("stream.ws")]
    [DisableRateLimiting]
    [ProducesResponseType(StatusCodes.Status101SwitchingProtocols)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status429TooManyRequests)]
    public Task<IActionResult> GetSocketStream(Guid id, CancellationToken cancellationToken)
        => WithRouteAsync(id, route => WithOriginAsync(route, origin => OpenSocketStreamAsync(id, route, origin, cancellationToken), cancellationToken), cancellationToken);

    private async Task<IActionResult> OpenSocketStreamAsync(Guid id, CameraMediaRoute route, CameraMediaOrigin origin, CancellationToken cancellationToken)
    {
        if (!HttpContext.WebSockets.IsWebSocketRequest)
        {
            return BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest, "This route accepts WebSocket connections only"));
        }

        var uri = origin.ResolveMseUri();
        if (uri is null)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "This camera has no such stream"));
        }

        var slotToken = Guid.NewGuid().ToString("N");
        if (!await slots.TryAcquireAsync(id, slotToken, options.Value.MaxViewers, cancellationToken))
        {
            throw new CameraViewerLimitExceededException(id);
        }

        CameraUpstreamResponse? upstream = null;
        try
        {
            upstream = await proxy.OpenAsync(uri, origin.Headers, cancellationToken);
            if ((int)upstream.StatusCode is < 200 or > 299)
            {
                upstream.Dispose();
                upstream = null;
                await slots.ReleaseAsync(id, slotToken);
                return Unavailable();
            }

            return Revocable(route, new CameraSocketStreamResult(
                upstream,
                options.Value,
                new CameraViewerSlot(
                    () => slots.RenewAsync(id, slotToken, options.Value.MaxViewers),
                    () => slots.ReleaseAsync(id, slotToken),
                    slots.RenewInterval, clock),
                loggerFactory.CreateLogger<CameraSocketStreamResult>()));
        }
        catch
        {
            upstream?.Dispose();
            await slots.ReleaseAsync(id, slotToken);
            throw;
        }
    }

    private Task<IActionResult> WithEventMediaAsync(
        Guid id,
        string eventId,
        Func<CameraMediaOrigin, string, Uri?> resolve,
        string missingDetail,
        TimeSpan deadline,
        CameraMediaKind kind,
        CancellationToken cancellationToken)
    {
        if (!CameraEventId.IsValid(eventId))
        {
            return Task.FromResult<IActionResult>(BadRequest(CreateProblem(
                StatusCodes.Status400BadRequest, "That is not a valid event id.")));
        }

        return WithOriginAsync(id, async origin =>
        {
            var uri = resolve(origin, eventId);
            if (uri is null)
            {
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, missingDetail));
            }

            var slotToken = Guid.NewGuid().ToString("N");
            if (!await slots.TryAcquireAsync(
                    id, slotToken, options.Value.MaxEventMedia, cancellationToken, CameraSlotBudget.EventMedia))
            {
                throw new CameraEventMediaLimitExceededException(id);
            }

            try
            {
                var upstream = await proxy.OpenAsync(uri, origin.Headers, cancellationToken, deadline);
                return new CameraStreamResult(upstream, kind, new CameraViewerSlot(
                    () => slots.RenewAsync(id, slotToken, options.Value.MaxEventMedia, CameraSlotBudget.EventMedia),
                    () => slots.ReleaseAsync(id, slotToken, CameraSlotBudget.EventMedia),
                    slots.RenewInterval, clock));
            }
            catch
            {
                await slots.ReleaseAsync(id, slotToken, CameraSlotBudget.EventMedia);
                throw;
            }
        }, cancellationToken);
    }

    private Task<IActionResult> WithOriginAsync(
        Guid id, Func<CameraMediaOrigin, Task<IActionResult>> use, CancellationToken cancellationToken)
        => WithRouteAsync(id, route => WithOriginAsync(route, use, cancellationToken), cancellationToken);

    private async Task<IActionResult> WithOriginAsync(
        CameraMediaRoute route, Func<CameraMediaOrigin, Task<IActionResult>> use, CancellationToken cancellationToken)
    {
        var origin = await origins.ResolveAsync(
            route.PluginInstanceId, route.ExternalId, cancellationToken);

        return origin is null ? Unavailable() : await use(origin);
    }

    private async Task<IActionResult> WithRouteAsync(
        Guid id, Func<CameraMediaRoute, Task<IActionResult>> use, CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(CreateProblem(StatusCodes.Status401Unauthorized, "Invalid session"));
        }

        try
        {
            var route = await access.ResolveAsync(userId, id, cancellationToken);
            if (route is null)
            {
                return NotFound(CreateProblem(StatusCodes.Status404NotFound, "This device has no camera media"));
            }

            return await use(route);
        }
        catch (DeviceNotFoundException)
        {
            return NotFound(CreateProblem(StatusCodes.Status404NotFound, "Device not found"));
        }
        catch (DeviceAccessDeniedException)
        {
            return StatusCode(StatusCodes.Status403Forbidden, CreateProblem(StatusCodes.Status403Forbidden, "Access denied"));
        }
        catch (CameraUpstreamUnavailableException)
        {
            return Unavailable();
        }
        catch (InvalidCameraMediaOriginException)
        {
            return Unavailable();
        }
    }

    private ObjectResult Withheld(CameraStillWithholding withheld) => StatusCode(
        StatusCodes.Status409Conflict,
        withheld switch
        {
            CameraStillWithholding.PrivacyShutterClosed => CreateProblemWithCode(
                StatusCodes.Status409Conflict, "PrivacyShutterClosed",
                "The camera's privacy shutter is closed, so no still is served."),
            _ => CreateProblemWithCode(
                StatusCodes.Status409Conflict, "LivestreamPrivacyOn",
                "Livestream privacy is on for this camera, so no still is served."),
        });

    private ObjectResult Unavailable() => StatusCode(
        StatusCodes.Status503ServiceUnavailable,
        CreateProblem(StatusCodes.Status503ServiceUnavailable, "The camera is not available right now"));

    private async Task<IActionResult> NothingToOfferAsync(
        CameraMediaRoute route,
        CancellationToken cancellationToken)
    {
        var obstacle = await obstacles
            .ForAsync(route.PluginInstanceId, route.ExternalId, cancellationToken)
            .ConfigureAwait(false);

        return obstacle switch
        {
            CameraTransportObstacle.MediaPlaneNotConfigured => StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                CreateProblemWithCode(
                    StatusCodes.Status503ServiceUnavailable,
                    "MediaPlaneNotConfigured",
                    "This camera can only be watched through a media plane, and none is configured here.")),
            CameraTransportObstacle.MediaPlaneTransportDisabled => StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                CreateProblemWithCode(
                    StatusCodes.Status503ServiceUnavailable,
                    "MediaPlaneTransportDisabled",
                    "This camera can only be watched through the media plane, and an administrator has "
                    + "switched its transports off.")),
            _ => Unavailable(),
        };
    }
}
