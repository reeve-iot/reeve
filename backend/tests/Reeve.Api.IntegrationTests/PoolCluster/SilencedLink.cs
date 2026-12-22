using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Reeve.Api.IntegrationTests.PoolCluster;

internal sealed class SilencedLink : IAsyncDisposable
{
    private readonly ConcurrentBag<TcpListener> listeners = [];
    private readonly ConcurrentBag<TcpClient> connections = [];
    private readonly CancellationTokenSource ended = new();
    private readonly TaskCompletionSource silenced = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int carried;

    public SilencedLink()
    {
        Backend = new SilencedHandler(this);
    }

    public DelegatingHandler Backend { get; }

    public bool Carried => Volatile.Read(ref carried) > 0;

    public int Forward(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        listeners.Add(listener);
        _ = AcceptAsync(listener, port);
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public void Silence() => silenced.TrySetResult();

    public async ValueTask DisposeAsync()
    {
        await ended.CancelAsync();
        foreach (var listener in listeners)
        {
            listener.Dispose();
        }

        foreach (var connection in connections)
        {
            connection.Dispose();
        }
    }

    private async Task AcceptAsync(TcpListener listener, int port)
    {
        while (!ended.IsCancellationRequested)
        {
            try
            {
                var near = await listener.AcceptTcpClientAsync(ended.Token);
                connections.Add(near);
                if (silenced.Task.IsCompleted)
                {
                    continue;
                }

                var far = new TcpClient();
                connections.Add(far);
                await far.ConnectAsync(IPAddress.Loopback, port, ended.Token);
                Interlocked.Increment(ref carried);
                _ = CarryAsync(near, far);
                _ = CarryAsync(far, near);
            }
            catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task CarryAsync(TcpClient from, TcpClient to)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (await from.GetStream().ReadAsync(buffer, ended.Token) is > 0 and var read)
            {
                if (!silenced.Task.IsCompleted)
                {
                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read), ended.Token);
                }
            }

            if (!silenced.Task.IsCompleted)
            {
                to.Close();
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private sealed class SilencedHandler(SilencedLink link) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            link.silenced.Task.IsCompleted
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("The replica is cut off."))
                : base.SendAsync(request, cancellationToken);
    }
}
