using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Pools.Egress;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

public sealed class PoolEgressRelayTests
{
    private const string TargetHost = "target.example.test";
    private const int StreamLength = 4 * 1024 * 1024;

    private static byte[] Pattern(int seed)
    {
        var data = new byte[StreamLength];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task<byte[]> HashOfAllReceivedAsync(Socket socket)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None);
            if (read == 0)
            {
                return hash.GetHashAndReset();
            }

            hash.AppendData(buffer, 0, read);
        }
    }

    private static async Task<bool> EndsAsync(Socket socket)
    {
        var buffer = new byte[1024];
        while (true)
        {
            try
            {
                if (await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None) == 0)
                {
                    return true;
                }
            }
            catch (SocketException)
            {
                return true;
            }
        }
    }

    [Fact]
    public async Task Bytes_larger_than_the_relay_buffer_arrive_intact_in_both_directions()
    {
        var fromClient = Pattern(1);
        var fromTarget = Pattern(2);
        var targetReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
        {
            var sending = socket.SendAsync(fromTarget, SocketFlags.None);
            targetReceived.SetResult(await HashOfAllReceivedAsync(socket));
            await sending;
            socket.Shutdown(SocketShutdown.Send);
        });
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);
        client.Reply.Should().Be(Socks5Reply.Succeeded);

        var sending = client.SendAsync(fromClient);
        var receiving = client.ReadExactlyAsync(StreamLength, "the body from the target");
        await Awaited.For(sending, "the client to send its body");
        client.ShutdownSend();
        var received = await Awaited.For(receiving, "the body from the target");

        SHA256.HashData(received).Should().Equal(SHA256.HashData(fromTarget));
        (await Awaited.For(targetReceived.Task, "the target to read the body")).Should().Equal(SHA256.HashData(fromClient));
        (await client.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task Data_sent_in_the_write_of_the_request_reaches_the_target_after_the_reply_in_order()
    {
        var targetReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
            targetReceived.SetResult(await LoopbackTarget.ReadToEndAsync(socket)));
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(
            instance, TargetHost, rig.Target.Port, trailing: Encoding.ASCII.GetBytes("first,"));

        client.Reply.Should().Be(Socks5Reply.Succeeded);
        await client.SendAsync(Encoding.ASCII.GetBytes("second"));
        client.ShutdownSend();

        Encoding.ASCII.GetString(await Awaited.For(targetReceived.Task, "the target to read both writes")).Should().Be("first,second");
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_side_that_stops_sending_still_receives_the_rest()
    {
        var targetReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
        {
            targetReceived.SetResult(await LoopbackTarget.ReadToEndAsync(socket));
            await socket.SendAsync(Encoding.ASCII.GetBytes("the rest of the response"), SocketFlags.None);
        });
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        await client.SendAsync(Encoding.ASCII.GetBytes("the request"));
        client.ShutdownSend();

        Encoding.ASCII.GetString(await client.ReadToEndAsync("the rest of the response")).Should().Be("the rest of the response");
        Encoding.ASCII.GetString(await Awaited.For(targetReceived.Task, "the target to read the request")).Should().Be("the request");
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_target_that_stops_sending_still_receives_the_rest()
    {
        var targetReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
        {
            await socket.SendAsync(Encoding.ASCII.GetBytes("early"), SocketFlags.None);
            socket.Shutdown(SocketShutdown.Send);
            targetReceived.SetResult(await LoopbackTarget.ReadToEndAsync(socket));
        });
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        Encoding.ASCII.GetString(await client.ReadToEndAsync("the early bytes of the target")).Should().Be("early");
        await client.SendAsync(Encoding.ASCII.GetBytes("late"));
        client.ShutdownSend();

        Encoding.ASCII.GetString(await Awaited.For(targetReceived.Task, "the target to read the late bytes")).Should().Be("late");
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task Both_sockets_are_released_when_the_client_disappears()
    {
        var targetEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
        {
            await socket.SendAsync(new byte[] { 1 }, SocketFlags.None);
            targetEnded.SetResult(await EndsAsync(socket));
        });
        var instance = rig.Open(TargetHost);
        var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);
        (await client.ReadExactlyAsync(1, "the first byte of the target")).Should().Equal(1);

        client.Abort();

        (await Awaited.For(targetEnded.Task, "the target to see its connection end")).Should().BeTrue();
        await rig.AssertIdleAsync();
        var grant = rig.Grants.Authenticate(PoolEgressListener.Loopback, 
            Encoding.UTF8.GetBytes(instance.Credentials.Username), Encoding.UTF8.GetBytes(instance.Credentials.Password))!;
        for (var slot = 0; slot < PoolEgressLimits.MaxConnectionsPerInstance; slot++)
        {
            grant.TryEnter().Should().BeTrue("the relay gave its slot back");
        }
    }

    [Fact]
    public async Task A_relay_ends_when_its_instance_stops()
    {
        var targetEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
        {
            await socket.SendAsync(new byte[] { 1 }, SocketFlags.None);
            targetEnded.SetResult(await EndsAsync(socket));
        });
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);
        (await client.ReadExactlyAsync(1, "the first byte of the target")).Should().Equal(1);

        rig.Grants.Close(instance.Binding);

        (await client.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        (await Awaited.For(targetEnded.Task, "the target to see its connection end")).Should().BeTrue();
        await rig.AssertIdleAsync();
    }

    [Fact]
    public async Task A_closed_connection_is_logged_with_its_bytes_in_each_direction()
    {
        await using var rig = await EgressProxyRig.StartAsync(async socket =>
        {
            var received = new byte[5];
            var total = 0;
            while (total < received.Length)
            {
                total += await socket.ReceiveAsync(received.AsMemory(total), SocketFlags.None);
            }

            await socket.SendAsync(Encoding.ASCII.GetBytes("abc"), SocketFlags.None);
            await LoopbackTarget.ReadToEndAsync(socket);
        });
        var instance = rig.Open(TargetHost);
        await using var client = await rig.ConnectAsync(instance, TargetHost, rig.Target.Port);

        await client.SendAsync(Encoding.ASCII.GetBytes("hello"));
        (await client.ReadExactlyAsync(3, "the answer of the target")).Should().Equal(Encoding.ASCII.GetBytes("abc"));
        client.ShutdownSend();
        (await client.ReadToEndAsync("the end of the relay")).Should().BeEmpty();
        await rig.AssertIdleAsync();

        var logged = rig.Logs.Entries.Should().ContainSingle(entry => entry.Message.StartsWith("Plugin connection ")).Subject;
        logged.Level.Should().Be(LogLevel.Information);
        logged.Message.Should().Be($"Plugin connection {TargetHost}:{rig.Target.Port} closed after 0ms, 5 bytes sent, 3 bytes received");
    }
}
