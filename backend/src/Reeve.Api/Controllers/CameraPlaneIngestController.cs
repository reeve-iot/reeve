using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.Controllers;

/// <summary>What the media plane pulls a camera it cannot dial from. The plane offers and the camera
/// answers, the direction a Matter camera is known to work in; no viewer ever reaches this route.</summary>
[ApiController]
[AllowAnonymous]
[Route(MediaPlaneIngestRoute.Prefix)]
public sealed partial class CameraPlaneIngestController(
    IOptions<CameraMediaPlaneOptions> options,
    MediaPlaneIngestNegotiator negotiator,
    MediaPlaneIngestSessions sessions,
    ILogger<CameraPlaneIngestController> logger) : ControllerBase
{
    /// <summary>Deliberately no Accept-Patch: the plane's client applies an answer once and takes no
    /// candidate after it, so advertising a trickle it will not use only invites one.</summary>
    [HttpOptions("{pluginInstanceId:guid}/{reference}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public IActionResult Describe(Guid pluginInstanceId, string reference)
    {
        if (Camera(pluginInstanceId, reference) is null)
        {
            return Unauthenticated();
        }

        Response.Headers.Append("Accept-Post", "application/sdp");
        return NoContent();
    }

    [HttpPost("{pluginInstanceId:guid}/{reference}")]
    [ProducesResponseType(StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Negotiate(Guid pluginInstanceId, string reference, CancellationToken cancellationToken)
    {
        if (Camera(pluginInstanceId, reference) is not { } deviceSourceId)
        {
            return Unauthenticated();
        }

        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var offer = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(offer))
        {
            return BadRequest();
        }

        if (!sessions.HasRoomFor(pluginInstanceId, deviceSourceId))
        {
            logger.LogWarning(
                "This replica is holding {Held} media-plane negotiations, which is all it has room for.",
                sessions.Count);
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (await sessions.EndCameraAsync(pluginInstanceId, deviceSourceId))
        {
            LogPlaneSessionEnded(logger, deviceSourceId);
        }

        var negotiated = await negotiator.NegotiateAsync(pluginInstanceId, deviceSourceId, offer, cancellationToken);
        if (negotiated.Session is null || negotiated.AnswerSdp is null)
        {
            LogCameraDidNotAnswer(logger, deviceSourceId, negotiated.Reason, negotiated.Detail ?? string.Empty);
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (sessions.Add(pluginInstanceId, deviceSourceId, negotiated.Session) is not { } handle)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        Response.Headers.Location = new Uri(
            options.Value.IngestAddress!,
            MediaPlaneIngestRoute.SessionFor(pluginInstanceId, deviceSourceId, handle)).ToString();

        return new ContentResult
        {
            Content = negotiated.AnswerSdp,
            ContentType = "application/sdp",
            StatusCode = StatusCodes.Status201Created,
        };
    }

    [HttpDelete("{pluginInstanceId:guid}/{reference}/session/{handle:guid}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> End(Guid pluginInstanceId, string reference, Guid handle)
    {
        if (Camera(pluginInstanceId, reference) is null)
        {
            return Unauthenticated();
        }

        return await sessions.EndAsync(handle) ? Ok() : NotFound();
    }

    private string? Camera(Guid pluginInstanceId, string reference)
    {
        if (MediaPlaneIngestCredential.For(options.Value) is not { } credential
            || !MediaPlaneIngestRoute.TryReadReference(reference, out var deviceSourceId))
        {
            return null;
        }

        var path = MediaPlanePathNames.For(pluginInstanceId, deviceSourceId);
        var (username, password) = Presented();
        return credential.Matches(path, username, password) ? deviceSourceId : null;
    }

    private (string? Username, string? Password) Presented()
    {
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var header)
            || !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is null)
        {
            return (null, null);
        }

        try
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
            var separator = pair.IndexOf(':', StringComparison.Ordinal);
            return separator < 0 ? (null, null) : (pair[..separator], pair[(separator + 1)..]);
        }
        catch (FormatException)
        {
            return (null, null);
        }
    }

    private UnauthorizedResult Unauthenticated()
    {
        Response.Headers.WWWAuthenticate = "Basic realm=\"reeve-camera-plane\"";
        return Unauthorized();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The media plane re-pulled {SourceId}; the session it had here was ended first.")]
    private static partial void LogPlaneSessionEnded(ILogger logger, string sourceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The camera behind {SourceId} did not answer the plane: {Reason}. {Detail}")]
    private static partial void LogCameraDidNotAnswer(ILogger logger, string sourceId, CameraEndReason reason, string detail);
}
