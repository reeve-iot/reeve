using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Reeve.Tests.Shared;

internal sealed class RecordingSocksServer : IAsyncDisposable
{
    public const byte Succeeded = 0;
    public const byte GeneralFailure = 1;
    public const byte NotAllowed = 2;
    public const byte HostUnreachable = 4;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopped = new();
    private readonly Func<SocksConnection, SocksAnswer> decide;
    private readonly object gate = new();
    private readonly List<SocksConnection> connections = [];
    private readonly List<Task> handlers = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];
    private readonly Task acceptLoop;

    public RecordingSocksServer(Func<SocksConnection, SocksAnswer> decide)
    {
        this.decide = decide;
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = AcceptAsync();
    }

    public int Port { get; }

    public IReadOnlyList<SocksConnection> Connections
    {
        get
        {
            lock (gate)
            {
                return connections.ToList();
            }
        }
    }

    public async Task<IReadOnlyList<SocksConnection>> WaitForConnectionsAsync(int count)
    {
        TaskCompletionSource signal;
        lock (gate)
        {
            if (connections.Count >= count)
            {
                return connections.ToList();
            }

            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((count, signal));
        }

        try
        {
            await signal.Task.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The SOCKS server waited {HangGuard.TotalSeconds:0} s for {count} connections and saw {Connections.Count}.");
        }

        return Connections;
    }

    public async ValueTask DisposeAsync()
    {
        await stopped.CancelAsync();
        listener.Stop();
        SocksConnection[] open;
        lock (gate)
        {
            open = [.. connections];
        }

        foreach (var connection in open)
        {
            connection.Abort();
        }

        await acceptLoop.WaitAsync(HangGuard);
        Task[] running;
        lock (gate)
        {
            running = [.. handlers];
        }

        await Task.WhenAll(running).WaitAsync(HangGuard);
        stopped.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync(stopped.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            var connection = new SocksConnection(socket);
            var running = ServeAsync(connection);
            lock (gate)
            {
                handlers.Add(running);
            }
        }
    }

    private async Task ServeAsync(SocksConnection connection)
    {
        try
        {
            using (connection)
            {
                var stream = connection.ClientStream;
                var greeting = await ReadAsync(stream, 2);
                connection.OfferedMethods = await ReadAsync(stream, greeting[1]);
                if (!connection.OfferedMethods.Contains((byte)2))
                {
                    await stream.WriteAsync(new byte[] { 5, 0xFF }, stopped.Token);
                    return;
                }

                await stream.WriteAsync(new byte[] { 5, 2 }, stopped.Token);
                var authHeader = await ReadAsync(stream, 2);
                connection.Username = Encoding.UTF8.GetString(await ReadAsync(stream, authHeader[1]));
                var passwordLength = (await ReadAsync(stream, 1))[0];
                connection.Password = Encoding.UTF8.GetString(await ReadAsync(stream, passwordLength));
                await stream.WriteAsync(new byte[] { 1, 0 }, stopped.Token);
                var request = await ReadAsync(stream, 4);
                connection.Command = request[1];
                connection.AddressType = request[3];
                connection.Host = request[3] switch
                {
                    3 => Encoding.ASCII.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1))[0])),
                    1 => new IPAddress(await ReadAsync(stream, 4)).ToString(),
                    _ => new IPAddress(await ReadAsync(stream, 16)).ToString(),
                };
                var port = await ReadAsync(stream, 2);
                connection.TargetPort = (port[0] << 8) | port[1];
                Publish(connection);
                var answer = decide(connection);
                if (answer.HoldReply is { } hold)
                {
                    await hold.WaitAsync(stopped.Token);
                }

                if (answer.Target is null)
                {
                    await stream.WriteAsync(new byte[] { 5, answer.Code, 0, 1, 0, 0, 0, 0, 0, 0 }, stopped.Token);
                    return;
                }

                using var target = new Socket(SocketType.Stream, ProtocolType.Tcp);
                await target.ConnectAsync(answer.Target, stopped.Token);
                connection.Target = target;
                await stream.WriteAsync(new byte[] { 5, Succeeded, 0, 1, 0, 0, 0, 0, 0, 0 }, stopped.Token);
                using var targetStream = new NetworkStream(target, ownsSocket: false);
                await Task.WhenAll(
                    Pump(stream, targetStream, target, SocketShutdown.Send),
                    Pump(targetStream, stream, connection.Client, SocketShutdown.Send));
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException or EndOfStreamException)
        {
        }
        finally
        {
            connection.MarkClosed();
        }
    }

    private async Task Pump(Stream from, Stream to, Socket destination, SocketShutdown how)
    {
        try
        {
            await from.CopyToAsync(to, stopped.Token);
            destination.Shutdown(how);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
    }

    private void Publish(SocksConnection connection)
    {
        lock (gate)
        {
            connections.Add(connection);
            foreach (var wait in waiting.Where(wait => connections.Count >= wait.Count).ToList())
            {
                waiting.Remove(wait);
                wait.Signal.TrySetResult();
            }
        }
    }

    private async Task<byte[]> ReadAsync(Stream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer, stopped.Token);
        return buffer;
    }
}

internal sealed class SocksConnection(Socket client) : IDisposable
{
    private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public byte[] OfferedMethods { get; set; } = [];

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public byte Command { get; set; }

    public byte AddressType { get; set; }

    public string Host { get; set; } = string.Empty;

    public int TargetPort { get; set; }

    public Socket Client => client;

    public Socket? Target { get; set; }

    public NetworkStream ClientStream { get; } = new(client, ownsSocket: false);

    public async Task WaitClosedAsync()
    {
        try
        {
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The proxy connection to {Host}:{TargetPort} was not closed within 60 s.");
        }
    }

    public void MarkClosed() => closed.TrySetResult();

    public void Abort()
    {
        try
        {
            client.Dispose();
            Target?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        ClientStream.Dispose();
        client.Dispose();
    }
}

internal readonly record struct SocksAnswer(byte Code, IPEndPoint? Target, Task? HoldReply = null)
{
    public static SocksAnswer Held(Task release, IPEndPoint target) => new(RecordingSocksServer.Succeeded, target, release);

    public static SocksAnswer Relay(IPEndPoint target) => new(RecordingSocksServer.Succeeded, target);

    public static SocksAnswer Refuse(byte code) => new(code, null);
}
