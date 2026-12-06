using AwesomeAssertions;
using Xunit;
using System.Net;
using System.Net.Sockets;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class LoopbackTarget : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly Func<Socket, Task> handler;
    private readonly object gate = new();
    private readonly List<Socket> sockets = [];
    private readonly List<Task> handlers = [];
    private readonly List<Exception> failures = [];
    private readonly Task acceptLoop;
    private int accepted;

    public LoopbackTarget(Func<Socket, Task>? handler = null)
    {
        this.handler = handler ?? Echo;
        listener.Start();
        EndPoint = (IPEndPoint)listener.LocalEndpoint;
        acceptLoop = AcceptAsync();
    }

    public IPEndPoint EndPoint { get; }

    public int Port => EndPoint.Port;

    public int Accepted => Volatile.Read(ref accepted);

    public static async Task Echo(Socket socket)
    {
        var buffer = new byte[4096];
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
            if (read == 0)
            {
                socket.Shutdown(SocketShutdown.Send);
                return;
            }

            await socket.SendAsync(buffer.AsMemory(0, read), SocketFlags.None);
        }
    }

    public static async Task<byte[]> ReadToEndAsync(Socket socket)
    {
        using var collected = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
            if (read == 0)
            {
                return collected.ToArray();
            }

            collected.Write(buffer, 0, read);
        }
    }

    public async Task ProbeAsync()
    {
        await using var probe = await SocksClient.ConnectAsync(EndPoint);
        await probe.SendAsync([0x2A]);
        (await probe.ReadExactlyAsync(1, "the echo of the probe")).Should().Equal(0x2A);
        Accepted.Should().Be(1, "only the probe may have reached the target");
    }

    public async ValueTask DisposeAsync()
    {
        listener.Stop();
        Socket[] open;
        lock (gate)
        {
            open = [.. sockets];
        }

        foreach (var socket in open)
        {
            socket.Dispose();
        }

        await Awaited.For(acceptLoop, "the target's accept loop to end");
        Task[] running;
        lock (gate)
        {
            running = [.. handlers];
        }

        await Awaited.For(Task.WhenAll(running), "the target's handlers to end");
        lock (gate)
        {
            failures.Should().BeEmpty("a handler of the target failed");
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket socket;
            try
            {
                socket = await listener.AcceptSocketAsync();
            }
            catch (Exception exception) when (exception is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }

            Interlocked.Increment(ref accepted);
            var running = HandleAsync(socket);
            lock (gate)
            {
                sockets.Add(socket);
                handlers.Add(running);
            }
        }
    }

    private async Task HandleAsync(Socket socket)
    {
        try
        {
            await handler(socket);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or SocketException)
        {
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                failures.Add(exception);
            }
        }
        finally
        {
            socket.Dispose();
        }
    }
}
