using AwesomeAssertions;
using Xunit;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Reeve.Infrastructure.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

internal sealed class SocksClient(Socket socket) : IAsyncDisposable
{
    private Task<Socks5Reply>? begun;

    public Socket Socket => socket;

    public Socks5Reply Reply { get; private set; }

    public static async Task<SocksClient> ConnectAsync(IPEndPoint endPoint)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await Awaited.For(socket.ConnectAsync(endPoint, TestContext.Current.CancellationToken).AsTask(), $"a connection to {endPoint}");
            return new SocksClient(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public Task SendAsync(byte[] data) =>
        Awaited.For(socket.SendAsync(data, SocketFlags.None, TestContext.Current.CancellationToken).AsTask(), "a send to the peer");

    public async Task<byte[]> ReadExactlyAsync(int count, string what)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var received = await Awaited.For(
                socket.ReceiveAsync(buffer.AsMemory(read), SocketFlags.None, TestContext.Current.CancellationToken).AsTask(), what);
            if (received == 0)
            {
                throw new EndOfStreamException($"The peer closed the connection after {read} of {count} bytes of {what}.");
            }

            read += received;
        }

        return buffer;
    }

    public async Task<byte[]> ReadToEndAsync(string what)
    {
        using var collected = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int received;
            try
            {
                received = await Awaited.For(
                    socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, TestContext.Current.CancellationToken).AsTask(), what);
            }
            catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionReset)
            {
                return collected.ToArray();
            }

            if (received == 0)
            {
                return collected.ToArray();
            }

            collected.Write(buffer, 0, received);
        }
    }

    public async Task<byte> AuthenticateAsync(string username, string password)
    {
        await SendAsync([5, 1, 2]);
        (await ReadExactlyAsync(2, "the method selection")).Should().Equal(5, 2);
        var user = Encoding.UTF8.GetBytes(username);
        var pass = Encoding.UTF8.GetBytes(password);
        await SendAsync([1, (byte)user.Length, .. user, (byte)pass.Length, .. pass]);
        return (await ReadExactlyAsync(2, "the authentication status"))[1];
    }

    public void BeginRequest(string host, int port) => begun = RequestAsync(host, port);

    public async Task ObserveRequestAsync()
    {
        if (begun is null)
        {
            return;
        }

        try
        {
            await begun;
        }
        catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    public Task<Socks5Reply> ReplyTask() => begun ?? throw new InvalidOperationException("No request was begun.");

    public async Task<Socks5Reply> RequestAsync(string host, int port, byte command = 1, byte[]? trailing = null)
    {
        var request = new List<byte> { 5, command, 0 };
        if (host.StartsWith('['))
        {
            request.Add(4);
            request.AddRange(IPAddress.Parse(host[1..^1]).GetAddressBytes());
        }
        else if (IPAddress.TryParse(host, out var address))
        {
            request.Add(1);
            request.AddRange(address.GetAddressBytes());
        }
        else
        {
            var name = Encoding.ASCII.GetBytes(host);
            request.Add(3);
            request.Add((byte)name.Length);
            request.AddRange(name);
        }

        request.Add((byte)(port >> 8));
        request.Add((byte)port);
        if (trailing is not null)
        {
            request.AddRange(trailing);
        }

        await SendAsync([.. request]);
        var reply = await ReadExactlyAsync(10, "the reply to the request");
        Reply = (Socks5Reply)reply[1];
        return Reply;
    }

    public void ShutdownSend() => socket.Shutdown(SocketShutdown.Send);

    public void Abort()
    {
        socket.LingerState = new LingerOption(true, 0);
        socket.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
