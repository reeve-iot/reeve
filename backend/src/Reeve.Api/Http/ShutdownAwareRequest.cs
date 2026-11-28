using System.Net.WebSockets;

namespace Reeve.Api.Http;

internal static class ShutdownAwareRequest
{
    internal static CancellationToken StoppingToken(this HttpContext context) =>
        context.RequestServices?.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;

    internal static CancellationTokenSource LinkedToShutdown(this HttpContext context) =>
        CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, context.StoppingToken());

    internal static ShutdownCloseScope CloseSocketOnShutdown(
        this HttpContext context, WebSocket socket, SemaphoreSlim? sendLock, string reason, TimeSpan? grace = null) =>
        new(context, ct => CloseOutputGoingAwayAsync(socket, sendLock, reason, ct), grace);

    internal static async Task CloseOutputGoingAwayAsync(
        WebSocket socket, SemaphoreSlim? sendLock, string reason, CancellationToken cancellationToken)
    {
        if (sendLock is not null)
        {
            await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, reason, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            sendLock?.Release();
        }
    }
}

internal sealed class ShutdownCloseScope : IDisposable
{
    internal static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource ended;
    private readonly CancellationTokenRegistration registration;
    private readonly Func<CancellationToken, Task> sendClose;
    private readonly TimeSpan grace;

    internal ShutdownCloseScope(HttpContext context, Func<CancellationToken, Task> sendClose, TimeSpan? grace = null)
    {
        this.sendClose = sendClose;
        this.grace = grace ?? CloseGrace;
        ended = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        registration = context.StoppingToken().Register(static state => _ = ((ShutdownCloseScope)state!).CloseThenEndAsync(), this);
    }

    internal CancellationToken Token => ended.Token;

    private async Task CloseThenEndAsync()
    {
        try
        {
            using var deadline = new CancellationTokenSource(grace);
            await sendClose(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        try
        {
            await ended.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        registration.Dispose();
        ended.Dispose();
    }
}
