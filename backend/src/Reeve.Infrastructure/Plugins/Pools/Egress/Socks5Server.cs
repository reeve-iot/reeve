using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Egress;

internal sealed partial class Socks5Server(
    ISocks5Authority authority,
    IPAddress address,
    int port,
    TimeSpan handshakeTimeout,
    int maxPendingHandshakes,
    int maxPendingPerSource,
    TimeProvider timeProvider,
    ILogger logger) : IAsyncDisposable
{
    private static readonly TimeSpan AcceptRetryDelay = TimeSpan.FromMilliseconds(100);

    private readonly Lock gate = new();
    private readonly Lock lifecycle = new();
    [SingleNodeState("The connections this process accepted on its own listener from its own pool replica. A peer replica accepts on its own listener, and a restarted process starts with none because the connections ended with it.")]
    private readonly HashSet<Socks5Connection> open = [];
    private readonly CancellationTokenSource stopSource = new();
    private TaskCompletionSource idle = NewIdle(completed: true);
    private TcpListener? listener;
    private IPEndPoint? endPoint;
    private Task acceptLoop = Task.CompletedTask;
    private Task? stopping;
    private bool startRequested;
    private bool stopRequested;
    private readonly PendingHandshakes pending = new(maxPendingHandshakes, maxPendingPerSource);
    private long lastRefusalLogged = long.MinValue;
    private int disposed;

    public IPEndPoint EndPoint =>
        endPoint ?? throw new InvalidOperationException("The SOCKS5 server has not been started.");

    public bool Stopped => Volatile.Read(ref stopping)?.IsCompletedSuccessfully == true;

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
        lock (lifecycle)
        {
            if (stopRequested || startRequested)
            {
                throw new InvalidOperationException("The SOCKS5 server was already started or stopped.");
            }

            startRequested = true;
            var tcp = new TcpListener(address, port);
            tcp.Start();
            listener = tcp;
            var bound = (IPEndPoint)tcp.LocalEndpoint;
            endPoint = bound;
            var wrongCredentials = new Socks5WrongCredentialsLog(timeProvider, logger, bound);
            var stopToken = stopSource.Token;
            acceptLoop = Task.Run(() => AcceptLoopAsync(tcp, wrongCredentials, stopToken), CancellationToken.None);
        }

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
            TcpListener? bound;
            Task loop;
            lock (lifecycle)
            {
                stopRequested = true;
                bound = listener;
                loop = acceptLoop;
            }

            await stopSource.CancelAsync();
            bound?.Stop();
            await loop;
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

    private async Task AcceptLoopAsync(TcpListener tcp, Socks5WrongCredentialsLog wrongCredentials, CancellationToken stopToken)
    {
        try
        {
            await AcceptConnectionsAsync(tcp, wrongCredentials, stopToken);
        }
        catch (Exception exception)
        {
            TryLogAcceptStopped(exception);
        }
    }

    private void TryLogAcceptStopped(Exception exception)
    {
        try
        {
            LogAcceptStopped(logger, endPoint, exception);
        }
        catch (Exception)
        {
            return;
        }
    }

    private bool RefusalLineDue()
    {
        while (true)
        {
            var last = Interlocked.Read(ref lastRefusalLogged);
            var now = timeProvider.GetTimestamp();
            if (last != long.MinValue && timeProvider.GetElapsedTime(last, now) < Socks5WrongCredentialsLog.Interval)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref lastRefusalLogged, now, last) == last)
            {
                return true;
            }
        }
    }

    private void TryLogRefusing(PendingAdmission admission, IPAddress? source)
    {
        try
        {
            if (admission == PendingAdmission.SourceFull)
            {
                LogRefusingSource(logger, endPoint, source, maxPendingPerSource);
                return;
            }

            var holder = LargestAuthenticatedHolder();
            if (holder is { } named)
            {
                LogRefusingHeld(logger, endPoint, maxPendingHandshakes, named.Name, named.Held);
            }
            else
            {
                LogRefusing(logger, endPoint, maxPendingHandshakes);
            }
        }
        catch (Exception)
        {
            return;
        }
    }

    private (string Name, int Held)? LargestAuthenticatedHolder()
    {
        lock (gate)
        {
            var largest = open
                .Select(connection => connection.PendingName)
                .OfType<string>()
                .GroupBy(name => name)
                .OrderByDescending(group => group.Count())
                .FirstOrDefault();
            return largest is null ? null : (largest.Key, largest.Count());
        }
    }

    private async Task AcceptConnectionsAsync(TcpListener tcp, Socks5WrongCredentialsLog wrongCredentials, CancellationToken stopToken)
    {
        while (!stopToken.IsCancellationRequested)
        {
            Socket accepted;
            try
            {
                accepted = await tcp.AcceptSocketAsync(stopToken);
            }
            catch (Exception exception) when (stopToken.IsCancellationRequested
                && exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException or SocketException)
            {
                return;
            }
            catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                continue;
            }
            catch (SocketException exception)
            {
                LogAcceptFailed(logger, endPoint, exception);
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

            Admit(accepted, wrongCredentials, stopToken);
        }
    }

    private void ReleasePending(IPAddress? source)
    {
        pending.Release(source);
    }

    private void Admit(Socket accepted, Socks5WrongCredentialsLog wrongCredentials, CancellationToken stopToken)
    {
        var source = (accepted.RemoteEndPoint as IPEndPoint)?.Address;
        var admission = pending.TryTake(source);
        if (admission != PendingAdmission.Admitted)
        {
            if (RefusalLineDue())
            {
                TryLogRefusing(admission, source);
            }

            accepted.Dispose();
            return;
        }

        var connection = new Socks5Connection(accepted, authority, handshakeTimeout, () => ReleasePending(source), timeProvider, logger, wrongCredentials, stopToken);
        lock (gate)
        {
            if (open.Add(connection) && open.Count == 1)
            {
                idle = NewIdle(completed: false);
            }
        }

        _ = Task.Run(() => RunAsync(connection), CancellationToken.None);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "The egress proxy on {EndPoint} is refusing connections: {Limit} handshakes are pending")]
    private static partial void LogRefusing(ILogger logger, IPEndPoint? endPoint, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The egress proxy on {EndPoint} is refusing connections: {Limit} handshakes are pending, {Held} of them held by authenticated connections of session {Session}")]
    private static partial void LogRefusingHeld(ILogger logger, IPEndPoint? endPoint, int limit, string session, int held);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The egress proxy on {EndPoint} is refusing connections from {Source}: {Limit} handshakes are pending from it")]
    private static partial void LogRefusingSource(ILogger logger, IPEndPoint? endPoint, IPAddress? source, int limit);

    [LoggerMessage(Level = LogLevel.Critical, Message = "The egress proxy on {EndPoint} stopped accepting connections")]
    private static partial void LogAcceptStopped(ILogger logger, IPEndPoint? endPoint, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The SOCKS5 server on {EndPoint} failed to accept a connection and tries again.")]
    private static partial void LogAcceptFailed(ILogger logger, IPEndPoint? endPoint, Exception exception);
}
