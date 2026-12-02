using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed partial class Socks5Server(
    ISocks5Authority authority,
    TimeSpan handshakeTimeout,
    int maxPendingHandshakes,
    TimeProvider timeProvider,
    ILogger logger) : IAsyncDisposable
{
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly Lock gate = new();
    private readonly HashSet<Socks5Connection> open = [];
    private readonly CancellationTokenSource stopSource = new();
    private TaskCompletionSource idle = NewIdle(completed: true);
    private TcpListener? listener;
    private IPEndPoint? endPoint;
    private Task acceptLoop = Task.CompletedTask;
    private Task? stopping;
    private int pending;
    private int started;
    private int disposed;

    public IPEndPoint EndPoint =>
        endPoint ?? throw new InvalidOperationException("The SOCKS5 server has not been started.");

    public int OpenConnections
    {
        get
        {
            lock (gate)
            {
                return open.Count;
            }
        }
    }

    public Task WhenIdleAsync()
    {
        lock (gate)
        {
            return idle.Task;
        }
    }

    public Task StartAsync()
    {
        if (Volatile.Read(ref stopping) is not null || Interlocked.Exchange(ref started, 1) == 1)
        {
            throw new InvalidOperationException("The SOCKS5 server was already started or stopped.");
        }

        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        listener = tcp;
        endPoint = (IPEndPoint)tcp.LocalEndpoint;
        acceptLoop = AcceptLoopAsync(tcp, stopSource.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        var current = Volatile.Read(ref stopping);
        if (current is null)
        {
            var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            current = Interlocked.CompareExchange(ref stopping, source.Task, null);
            if (current is null)
            {
                current = source.Task;
                _ = StopCoreAsync(source);
            }
        }

        return current.WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        await StopAsync(CancellationToken.None);
        stopSource.Dispose();
    }

    private static TaskCompletionSource NewIdle(bool completed)
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (completed)
        {
            source.SetResult();
        }

        return source;
    }

    private async Task StopCoreAsync(TaskCompletionSource done)
    {
        try
        {
            await stopSource.CancelAsync();
            listener?.Stop();
            await acceptLoop;
            Socks5Connection[] snapshot;
            lock (gate)
            {
                snapshot = [.. open];
            }

            await Task.WhenAll(snapshot.Select(connection => connection.Completed));
            done.SetResult();
        }
        catch (Exception exception)
        {
            done.SetException(exception);
        }
    }

    private async Task AcceptLoopAsync(TcpListener tcp, CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await tcp.AcceptSocketAsync(stopToken);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            catch (SocketException exception)
            {
                if (stopToken.IsCancellationRequested)
                {
                    return;
                }

                LogAcceptFailed(logger, exception);
                try
                {
                    await Task.Delay(AcceptRetryDelay, timeProvider, stopToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            Admit(accepted, stopToken);
        }
    }

    private void Admit(Socket accepted, CancellationToken stopToken)
    {
        if (Interlocked.Increment(ref pending) > maxPendingHandshakes)
        {
            Interlocked.Decrement(ref pending);
            accepted.Dispose();
            return;
        }

        var connection = new Socks5Connection(
            accepted, authority, handshakeTimeout, () => Interlocked.Decrement(ref pending), timeProvider, logger, stopToken);
        lock (gate)
        {
            if (open.Add(connection) && open.Count == 1)
            {
                idle = NewIdle(completed: false);
            }
        }

        _ = RunAsync(connection);
    }

    private async Task RunAsync(Socks5Connection connection)
    {
        try
        {
            await connection.RunAsync();
        }
        finally
        {
            TaskCompletionSource? released = null;
            lock (gate)
            {
                if (open.Remove(connection) && open.Count == 0)
                {
                    released = idle;
                }
            }

            released?.TrySetResult();
            connection.MarkCompleted();
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The SOCKS5 server failed to accept a connection and tries again.")]
    private static partial void LogAcceptFailed(ILogger logger, Exception exception);
}
