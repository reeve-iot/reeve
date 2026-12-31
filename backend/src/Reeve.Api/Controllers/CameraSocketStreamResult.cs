using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Http;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Cameras;
using Reeve.Infrastructure.Configuration;

namespace Reeve.Api.Controllers;

internal sealed class CameraSocketStreamResult(
    CameraUpstreamResponse upstream,
    CameraMediaOptions options,
    ILogger logger) : IActionResult
{
    private const int MaxHeadBytes = 4 * 1024 * 1024;

    private const int ReadChunkBytes = 64 * 1024;

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        using var beforeUpgrade = http.LinkedToShutdown();
        var cancellationToken = beforeUpgrade.Token;

        try
        {
            var head = await ReadHeadAsync(cancellationToken).ConfigureAwait(false);
            if (head is null)
            {
                await WriteFailureAsync(http.Response, cancellationToken).ConfigureAwait(false);
                return;
            }

            using var socket = await http.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await PumpAsync(socket, head.Value, http).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!http.RequestAborted.IsCancellationRequested && !http.Response.HasStarted)
            {
                http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }
        }
        catch (WebSocketException exception)
        {
            logger.LogDebug(exception, "Camera socket ended unexpectedly.");
        }
        finally
        {
            upstream.Dispose();
        }
    }

    private readonly record struct ReadHead(Fmp4StreamHead Head, byte[] Buffered);

    private async Task<ReadHead?> ReadHeadAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(options.StreamHeadTimeout);

        var buffer = new byte[ReadChunkBytes];
        var held = new MemoryStream();
        Fmp4StreamHead? best = null;
        long? settledAt = null;

        try
        {
            while (held.Length < MaxHeadBytes)
            {
                var read = await upstream.Body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                held.Write(buffer, 0, read);
                var candidate = Fmp4StreamReader.TryRead(held.GetBuffer().AsSpan(0, (int)held.Length),
                    upstream.ContentType);
                if (candidate is null)
                {
                    continue;
                }

                best = candidate;
                if (candidate.DescribesRealMedia)
                {
                    return new ReadHead(candidate, held.ToArray());
                }

                settledAt ??= Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(settledAt.Value) >= options.ParameterSetGrace)
                {
                    return new ReadHead(candidate, held.ToArray());
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Camera workload sent no usable stream header within {Timeout}.",
                options.StreamHeadTimeout);
        }

        return best is null ? null : new ReadHead(best, held.ToArray());
    }

    private async Task PumpAsync(WebSocket socket, ReadHead head, HttpContext http)
    {
        using var sendLock = new SemaphoreSlim(1, 1);
        using var closing = http.CloseSocketOnShutdown(socket, sendLock, "the replica is shutting down");
        using var streaming = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        var watching = WatchForCloseAsync(socket, streaming);

        try
        {
            await SendHandshakeAsync(socket, head.Head, sendLock, streaming.Token).ConfigureAwait(false);
            await SendAsync(socket, head.Head.InitSegment, sendLock, streaming.Token).ConfigureAwait(false);
            await SendAsync(socket, head.Buffered.AsMemory(head.Head.SourceLength), sendLock, streaming.Token)
                .ConfigureAwait(false);

            var buffer = new byte[ReadChunkBytes];
            while (!streaming.IsCancellationRequested)
            {
                var read = await upstream.Body.ReadAsync(buffer, streaming.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await SendAsync(socket, buffer.AsMemory(0, read), sendLock, streaming.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException) when (streaming.IsCancellationRequested)
        {
        }
        finally
        {
            if (!streaming.IsCancellationRequested)
            {
                await CloseQuietlyAsync(socket, WebSocketCloseStatus.NormalClosure, "upstream ended", sendLock)
                    .ConfigureAwait(false);
            }

            await streaming.CancelAsync().ConfigureAwait(false);
            await watching.ConfigureAwait(false);
        }
    }

    private static async ValueTask SendHandshakeAsync(
        WebSocket socket,
        Fmp4StreamHead head,
        SemaphoreSlim sendLock,
        CancellationToken cancellationToken)
    {
        var handshake = JsonSerializer.SerializeToUtf8Bytes(
            new CameraSocketHandshake("init", head.MimeTypes, head.DescribesRealMedia),
            JsonSerializerOptionsDefaults.CanonicalWire);
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(handshake.AsMemory(), WebSocketMessageType.Text, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async ValueTask SendAsync(
        WebSocket socket,
        ReadOnlyMemory<byte> payload,
        SemaphoreSlim sendLock,
        CancellationToken cancellationToken)
    {
        if (payload.IsEmpty)
        {
            return;
        }

        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(payload, WebSocketMessageType.Binary, true, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            sendLock.Release();
        }
    }

    private static async Task WatchForCloseAsync(WebSocket socket, CancellationTokenSource streaming)
    {
        var discard = new byte[256];
        try
        {
            while (!streaming.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(discard, streaming.Token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            await streaming.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task CloseQuietlyAsync(
        WebSocket socket,
        WebSocketCloseStatus status,
        string reason,
        SemaphoreSlim sendLock)
    {
        await sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(status, reason, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            sendLock.Release();
        }
    }

    private Task WriteFailureAsync(HttpResponse response, CancellationToken cancellationToken)
    {
        var (status, detail) = (int)upstream.StatusCode >= 400
            ? (StatusCodes.Status502BadGateway, "The camera workload answered unexpectedly")
            : (StatusCodes.Status503ServiceUnavailable, "The camera sent no usable video");

        response.StatusCode = status;
        return response.WriteAsJsonAsync(
            new ProblemDetails { Status = status, Detail = detail }.WithRequestContext(response.HttpContext),
            options: null,
            contentType: "application/problem+json",
            cancellationToken);
    }
}

internal sealed record CameraSocketHandshake(
    string Type,
    IReadOnlyList<string> MimeTypes,
    bool DescribesRealMedia);
