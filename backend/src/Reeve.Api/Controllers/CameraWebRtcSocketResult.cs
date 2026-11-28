using Reeve.Application.Cameras.MediaPlane;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Http;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.PluginAbstractions.Cameras;

namespace Reeve.Api.Controllers;

internal sealed class CameraWebRtcSocketResult(
    CameraMediaRoute route,
    CameraWebRtcSessionOptions options,
    ICameraWebRtcSessionOpener opener,
    CameraViewerSlot slot,
    ILogger logger,
    IViewerIceServers viewerIceServers,
    Guid userId,
    Guid cameraId) : IActionResult
{
    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        using var beforeUpgrade = http.LinkedToShutdown();
        var cancellationToken = beforeUpgrade.Token;
        var relay = new CameraWebRtcRelay(logger);
        ICameraWebRtcSession? session = null;
        var relaying = false;

        try
        {
            var opening = await opener.OpenAsync(
                    route.PluginInstanceId, route.ExternalId, options, relay, cancellationToken)
                .ConfigureAwait(false);

            session = opening.Session;
            if (session is null)
            {
                await WriteFailureAsync(http.Response, opening, cancellationToken).ConfigureAwait(false);
                return;
            }

            var iceServers = await viewerIceServers.ForSessionAsync(userId, cameraId, session is IMediaPlaneViewerSession).ConfigureAwait(false);

            using var socket = await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            if (session is IMediaPlaneViewerSession mediaPlane)
            {
                mediaPlane.ConfigureViewerIce(iceServers.IsConfigured);
            }

            relaying = true;
            using var sendLock = new SemaphoreSlim(1, 1);
            using var closing = http.CloseSocketOnShutdown(socket, sendLock, "the replica is shutting down");
            await relay.RunAsync(session, new WebSocketTransport(socket, sendLock), slot, closing.Token, iceServers)
                .ConfigureAwait(false);
            await CloseQuietlyAsync(socket).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!http.RequestAborted.IsCancellationRequested && !http.Response.HasStarted)
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Camera signalling socket ended unexpectedly.");
        }
        finally
        {
            if (!relaying)
            {
                if (session is not null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }

                await slot.ReleaseAsync().ConfigureAwait(false);
            }
        }
    }

    private static Task WriteFailureAsync(
        HttpResponse response, CameraWebRtcOpening opening, CancellationToken cancellationToken)
    {
        var status = opening.Reason == CameraEndReason.Unsupported
            ? StatusCodes.Status404NotFound
            : StatusCodes.Status503ServiceUnavailable;

        response.StatusCode = status;
        return response.WriteAsJsonAsync(
            new ProblemDetails
            {
                Status = status,
                Detail = opening.Detail ?? "The camera is not negotiating right now",
            },
            options: null,
            contentType: "application/problem+json",
            cancellationToken);
    }

    private static async Task CloseQuietlyAsync(WebSocket socket)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "session ended", CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
    }

    private sealed class WebSocketTransport(WebSocket socket, SemaphoreSlim sendLock) : ICameraSignalTransport
    {
        private const int MaxMessageBytes = 256 * 1024;

        private const int ReadChunkBytes = 8 * 1024;

        private readonly byte[] buffer = new byte[ReadChunkBytes];

        public async ValueTask SendAsync(string message, CancellationToken cancellationToken)
        {
            await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (socket.State is WebSocketState.CloseSent or WebSocketState.Closed or WebSocketState.Aborted)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                await socket.SendAsync(
                        Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                sendLock.Release();
            }
        }

        public async ValueTask<string?> ReceiveAsync(CancellationToken cancellationToken)
        {
            using var held = new MemoryStream();
            var usable = true;

            while (true)
            {
                var received = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                usable &= received.MessageType == WebSocketMessageType.Text
                    && held.Length + received.Count <= MaxMessageBytes;

                if (usable)
                {
                    held.Write(buffer, 0, received.Count);
                }

                if (received.EndOfMessage)
                {
                    return usable ? Encoding.UTF8.GetString(held.ToArray()) : string.Empty;
                }
            }
        }
    }
}
