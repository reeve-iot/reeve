using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;
using Reeve.MatterBridge.Protocol;

namespace Reeve.Infrastructure.Integrations.MatterBridge.Link;

internal sealed partial class MatterBridgeCameraRequests(
    MatterBridgeOptions options,
    IServiceScopeFactory scopeFactory,
    ISystemClock systemClock,
    MatterBridgeLinkSender sender,
    CancellationTokenSource linkStop,
    ILogger logger)
{
    private const int MaxSnapshotBytes = 2 * 1024 * 1024;

    internal async Task OnSnapshotRequestFrameAsync(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadSnapshotRequest(envelope) is { IsSuccess: true, Payload: { } snapshot })
        {
            await HandleSnapshotRequestAsync(snapshot).ConfigureAwait(false);
        }
    }

    internal async Task OnMediaTicketRequestFrameAsync(SessionEnvelope envelope)
    {
        if (MatterBridgeSessionFrames.TryReadMediaTicketRequest(envelope) is { IsSuccess: true, Payload: { } mediaTicket })
        {
            await HandleMediaTicketRequestAsync(mediaTicket).ConfigureAwait(false);
        }
    }

    private async Task HandleSnapshotRequestAsync(MatterBridgeSnapshotRequest request)
    {
        MatterBridgeSnapshotResponse response;
        if (!Guid.TryParse(request.LogicalDeviceId, out var deviceId))
        {
            response = SnapshotFailure(request.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Invalid logicalDeviceId '{request.LogicalDeviceId}'.");
        }
        else if (options.BridgeIdentityId is not { } bridgeUserId || bridgeUserId == Guid.Empty)
        {
            response = SnapshotFailure(request.CorrelationId, MatterBridgeProjection.NotVisibleReason, "The bridge has no identity to read as.");
        }
        else
        {
            response = await CaptureSnapshotAsync(request.CorrelationId, bridgeUserId, deviceId).ConfigureAwait(false);
        }

        await SendSnapshotResponseAsync(response, linkStop.Token).ConfigureAwait(false);
    }

    private async Task<MatterBridgeSnapshotResponse> CaptureSnapshotAsync(string correlationId, Guid bridgeUserId, Guid deviceId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var access = scope.ServiceProvider.GetRequiredService<ICameraMediaAccess>();
            var origins = scope.ServiceProvider.GetRequiredService<ICameraMediaOriginResolver>();
            var proxy = scope.ServiceProvider.GetRequiredService<CameraProxyClient>();
            var mediaOptions = scope.ServiceProvider.GetRequiredService<IOptions<CameraMediaOptions>>().Value;

            var route = await access.ResolveAsync(bridgeUserId, deviceId, linkStop.Token).ConfigureAwait(false);
            if (route is null)
            {
                return SnapshotFailure(correlationId, "NoSnapshot", "This device has no camera media.");
            }

            if (route.StillWithheldBy is not null)
            {
                return SnapshotFailure(correlationId, "Privacy", "The camera's privacy state withholds its still.");
            }

            var origin = await origins.ResolveAsync(route.PluginInstanceId, route.ExternalId, linkStop.Token).ConfigureAwait(false);
            var uri = origin?.ResolveSnapshotUri();
            if (origin is null || uri is null)
            {
                return SnapshotFailure(correlationId, "NoSnapshot", "This camera has no snapshot.");
            }

            using var upstream = await proxy
                .OpenAsync(uri, origin.Headers, linkStop.Token, mediaOptions.SnapshotTimeout)
                .ConfigureAwait(false);
            if (upstream.StatusCode != HttpStatusCode.OK)
            {
                return SnapshotFailure(correlationId, "Unreachable", $"The camera answered {(int)upstream.StatusCode}.");
            }

            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await upstream.Body.ReadAsync(chunk, linkStop.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxSnapshotBytes)
                {
                    return SnapshotFailure(correlationId, "TooLarge", $"The frame exceeds {MaxSnapshotBytes} bytes.");
                }
                await buffer.WriteAsync(chunk.AsMemory(0, read), linkStop.Token).ConfigureAwait(false);
            }

            if (buffer.Length == 0)
            {
                return SnapshotFailure(correlationId, "Unreachable", "The camera returned an empty frame.");
            }

            return new MatterBridgeSnapshotResponse(
                correlationId,
                Success: true,
                DataBase64: Convert.ToBase64String(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        }
        catch (Exception ex)
        {
            LogSnapshotFailed(logger, ex, deviceId);
            return SnapshotFailure(correlationId, "Unreachable", ex.Message);
        }
    }

    private static MatterBridgeSnapshotResponse SnapshotFailure(string correlationId, string errorCode, string message) =>
        new(correlationId, Success: false, ErrorCode: errorCode, ErrorMessage: message);

    private async Task HandleMediaTicketRequestAsync(MatterBridgeMediaTicketRequest request)
    {
        MatterBridgeMediaTicketResponse response;
        if (!Guid.TryParse(request.LogicalDeviceId, out var deviceId))
        {
            response = MediaTicketFailure(request.CorrelationId, MatterBridgeProjection.NotVisibleReason, $"Invalid logicalDeviceId '{request.LogicalDeviceId}'.");
        }
        else if (options.BridgeIdentityId is not { } bridgeUserId || bridgeUserId == Guid.Empty)
        {
            response = MediaTicketFailure(request.CorrelationId, MatterBridgeProjection.NotVisibleReason, "The bridge has no identity to read as.");
        }
        else
        {
            response = await IssueMediaTicketAsync(request.CorrelationId, bridgeUserId, deviceId).ConfigureAwait(false);
        }

        await SendMediaTicketResponseAsync(response, linkStop.Token).ConfigureAwait(false);
    }

    private async Task<MatterBridgeMediaTicketResponse> IssueMediaTicketAsync(string correlationId, Guid bridgeUserId, Guid deviceId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var access = scope.ServiceProvider.GetRequiredService<ICameraMediaAccess>();
            var tickets = scope.ServiceProvider.GetRequiredService<IMatterBridgeMediaTicketService>();

            var route = await access.ResolveAsync(bridgeUserId, deviceId, linkStop.Token).ConfigureAwait(false);
            if (route is null)
            {
                return MediaTicketFailure(correlationId, "NoStream", "This device has no camera media.");
            }

            var lifetime = TimeSpan.FromSeconds(Math.Max(1, options.MediaTicketLifetimeSeconds));
            var ticket = tickets.Issue(
                new MatterBridgeMediaTicket(deviceId, bridgeUserId, MatterBridgeWellKnownIds.MatterBridge),
                lifetime);

            return new MatterBridgeMediaTicketResponse(
                correlationId,
                Success: true,
                Ticket: ticket,
                StreamPath: MatterBridgeWellKnownIds.MediaStreamPath,
                ExpiresAtUtc: systemClock.UtcNow.Add(lifetime).ToString("O"));
        }
        catch (Exception ex)
        {
            LogMediaTicketFailed(logger, ex, deviceId);
            return MediaTicketFailure(correlationId, MatterBridgeProjection.NotVisibleReason, "The bridge identity may not view this device.");
        }
    }

    private static MatterBridgeMediaTicketResponse MediaTicketFailure(string correlationId, string errorCode, string message) =>
        new(correlationId, Success: false, ErrorCode: errorCode, ErrorMessage: message);

    private Task<bool> SendMediaTicketResponseAsync(MatterBridgeMediaTicketResponse response, CancellationToken ct) =>
        sender.SendCommandAsync(
            MatterBridgeCommandKinds.MediaTicketResponse,
            MatterBridgeSessionFrames.CreateMediaTicketResponseCommand(response, Guid.NewGuid()),
            response, ct);

    private Task<bool> SendSnapshotResponseAsync(MatterBridgeSnapshotResponse response, CancellationToken ct) =>
        sender.SendCommandAsync(
            MatterBridgeCommandKinds.SnapshotResponse,
            MatterBridgeSessionFrames.CreateSnapshotResponseCommand(response, Guid.NewGuid()),
            response, ct);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge snapshot for device {DeviceId} failed.")]
    private static partial void LogSnapshotFailed(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Matter bridge media ticket for device {DeviceId} failed.")]
    private static partial void LogMediaTicketFailed(ILogger logger, Exception exception, Guid deviceId);
}
