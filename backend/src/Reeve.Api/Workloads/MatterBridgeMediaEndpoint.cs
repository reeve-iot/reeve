using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Reeve.Api.Controllers;
using Reeve.Cluster.AspNetCore;
using Reeve.Application.Devices;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.Workloads;

public static partial class MatterBridgeMediaEndpoint
{
    private const string CameraUnavailableKey = "camera-unavailable";

    public const string Route = MatterBridgeWellKnownIds.MediaStreamPath;

    public const string TicketHeader = "X-Reeve-Media-Ticket";

    private const string BearerPrefix = "Bearer ";

    public static void MapMatterBridgeMedia(this WebApplication app)
    {
        app.MapGet(Route, HandleAsync)
            .AllowAnonymous()
            .AcknowledgeWrites()
            .DisableRateLimiting()
            .WithName("MatterBridgeMediaStream");
    }

    private static async Task HandleAsync(HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Reeve.MatterBridge.Media");

        var rateLimiter = context.RequestServices.GetRequiredService<IWorkloadHandshakeRateLimiter>();
        var source = context.Connection.RemoteIpAddress?.ToString();
        if (!await rateLimiter.TryAcquireAsync(source, context.RequestAborted).ConfigureAwait(false))
        {
            logger.LogWarning("Matter-bridge media request rate limit exceeded for source {Source}.", source ?? "unknown");
            await WriteAsync(context, StatusCodes.Status429TooManyRequests, "too-many-attempts");
            return;
        }

        var rawToken = ExtractBearerFromHeaderOnly(context);
        if (rawToken is null)
        {
            await WriteAsync(context, StatusCodes.Status401Unauthorized, "missing-credential");
            return;
        }

        var tokenService = context.RequestServices.GetRequiredService<IWorkloadTokenService>();
        var tokenInfo = await tokenService.ResolveAsync(rawToken, context.RequestAborted).ConfigureAwait(false);
        if (tokenInfo is null)
        {
            logger.LogWarning("Matter-bridge media request rejected: invalid/expired/revoked workload token.");
            await WriteAsync(context, StatusCodes.Status401Unauthorized, "invalid-credential");
            return;
        }

        try
        {
            await rateLimiter.ReleaseAsync(source, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to refund the handshake permit for an authenticated Matter-bridge media request (non-fatal).");
        }

        var presented = context.Request.Headers[TicketHeader].ToString();
        if (string.IsNullOrWhiteSpace(presented))
        {
            await WriteAsync(context, StatusCodes.Status403Forbidden, "ticket-missing");
            return;
        }

        var tickets = context.RequestServices.GetRequiredService<IMatterBridgeMediaTicketService>();
        var ticket = tickets.Redeem(presented);
        if (ticket is null)
        {
            logger.LogWarning(
                "Matter-bridge media request from instance {InstanceId} presented a ticket that is expired, edited or not ours.",
                tokenInfo.InstanceId);
            await WriteAsync(context, StatusCodes.Status403Forbidden, "ticket-invalid");
            return;
        }

        if (ticket.InstanceId != tokenInfo.InstanceId)
        {
            logger.LogWarning(
                "Matter-bridge media request rejected: ticket minted for {TicketInstanceId} presented with a token bound to {TokenInstanceId}.",
                ticket.InstanceId, tokenInfo.InstanceId);
            await WriteAsync(context, StatusCodes.Status403Forbidden, "ticket-instance-mismatch");
            return;
        }

        await ServeAsync(context, ticket, logger).ConfigureAwait(false);
    }

    private static async Task ServeAsync(HttpContext context, MatterBridgeMediaTicket ticket, ILogger logger)
    {
        var services = context.RequestServices;
        var access = services.GetRequiredService<ICameraMediaAccess>();
        var origins = services.GetRequiredService<ICameraMediaOriginResolver>();
        var slots = services.GetRequiredService<ICameraViewerSlotGate>();
        var proxy = services.GetRequiredService<CameraProxyClient>();
        var options = services.GetRequiredService<IOptions<CameraMediaOptions>>().Value;
        var clock = services.GetRequiredService<TimeProvider>();

        CameraMediaRoute? route;
        try
        {
            route = await access.ResolveAsync(ticket.BridgeUserId, ticket.DeviceId, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is DeviceAccessDeniedException or DeviceNotFoundException)
        {
            LogDeviceNoLongerPermitted(logger, ex, ticket.DeviceId);
            await WriteAsync(context, StatusCodes.Status403Forbidden, "device-not-visible");
            return;
        }

        if (route is null)
        {
            await WriteAsync(context, StatusCodes.Status404NotFound, "not-a-camera");
            return;
        }

        CameraMediaOrigin? origin;
        try
        {
            origin = await origins.ResolveAsync(route.PluginInstanceId, route.ExternalId, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (InvalidCameraMediaOriginException ex)
        {
            logger.LogWarning(ex, "The plugin owning device {DeviceId} named a media path outside its own origin.", ticket.DeviceId);
            await WriteAsync(context, StatusCodes.Status503ServiceUnavailable, CameraUnavailableKey);
            return;
        }

        if (origin is null)
        {
            await WriteAsync(context, StatusCodes.Status503ServiceUnavailable, CameraUnavailableKey);
            return;
        }

        Uri? upstreamUri;
        try
        {
            upstreamUri = origin.ResolveMseUri();
        }
        catch (InvalidCameraMediaOriginException ex)
        {
            logger.LogWarning(ex, "The plugin owning device {DeviceId} named a media path outside its own origin.", ticket.DeviceId);
            await WriteAsync(context, StatusCodes.Status503ServiceUnavailable, CameraUnavailableKey);
            return;
        }

        if (upstreamUri is null)
        {
            await WriteAsync(context, StatusCodes.Status404NotFound, "no-continuous-stream");
            return;
        }

        var slotToken = Guid.NewGuid().ToString("N");
        if (!await slots.TryAcquireAsync(ticket.DeviceId, slotToken, options.MaxViewers, context.RequestAborted).ConfigureAwait(false))
        {
            await WriteAsync(context, StatusCodes.Status429TooManyRequests, "viewer-limit");
            return;
        }

        try
        {
            var upstream = await proxy.OpenAsync(upstreamUri, origin.Headers, context.RequestAborted).ConfigureAwait(false);

            var result = new RevocableCameraStreamResult(new CameraStreamResult(upstream, CameraMediaKind.Video, new CameraViewerSlot(
                () => slots.RenewAsync(ticket.DeviceId, slotToken, options.MaxViewers),
                () => slots.ReleaseAsync(ticket.DeviceId, slotToken),
                slots.RenewInterval, clock), endsOnShutdown: true),
                services.GetRequiredService<Reeve.Api.Hubs.CredentialConnectionRegistry>(), ticket.BridgeUserId, route.ViewEndsAtUtc, clock);
            await result.ExecuteResultAsync(new ActionContext(context, new RouteData(), new ActionDescriptor()))
                .ConfigureAwait(false);
        }
        catch (CameraUpstreamUnavailableException)
        {
            await slots.ReleaseAsync(ticket.DeviceId, slotToken).ConfigureAwait(false);
            await WriteAsync(context, StatusCodes.Status503ServiceUnavailable, CameraUnavailableKey);
        }
        catch
        {
            await slots.ReleaseAsync(ticket.DeviceId, slotToken).ConfigureAwait(false);
            throw;
        }
    }

    private static string? ExtractBearerFromHeaderOnly(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        var trimmed = header.AsSpan().TrimStart();
        if (trimmed.Length <= BearerPrefix.Length ||
            !trimmed[..BearerPrefix.Length].Equals(BearerPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var value = trimmed[BearerPrefix.Length..].TrimStart().ToString();
        return value.Length > 0 ? value : null;
    }

    private static Task WriteAsync(HttpContext context, int statusCode, string reason)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsync(reason, context.RequestAborted);
    }

    internal static Task HandleForTestAsync(HttpContext context) => HandleAsync(context);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Matter-bridge media request for device {DeviceId} is no longer permitted.")]
    private static partial void LogDeviceNoLongerPermitted(ILogger logger, Exception exception, Guid deviceId);
}
