using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class PluginMqttBrokerCredentialTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static Reeve.Infrastructure.Tests.Security.TestAllowlist LoopbackListed() => new() { AllowedAddresses = { IPAddress.Loopback } };

    private static IMqttConnection Open(MqttConnectionOptions options)
    {
        var bag = PluginMqttWiring.WireMqttOutbound(
            PluginEgressScope.FromGrant(PluginHostScope.FromTokens([PluginHostScope.AnyHostToken])),
            allowlist: LoopbackListed());
        return ((IMqttEgress)bag[typeof(IMqttEgress)]).CreateMqttConnection(options);
    }

    private static async Task<string> ReadConnectPacketAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync().WaitAsync(Bound);
        var stream = client.GetStream();
        var header = await ReadExactlyAsync(stream, 1);
        var remaining = 0;
        var multiplier = 1;
        while (true)
        {
            var digit = (await ReadExactlyAsync(stream, 1))[0];
            remaining += (digit & 0x7F) * multiplier;
            if ((digit & 0x80) == 0) break;
            multiplier *= 128;
        }
        header[0].Should().Be(0x10, "the first packet a client sends is CONNECT");
        return Encoding.UTF8.GetString(await ReadExactlyAsync(stream, remaining));
    }

    private static async Task<byte[]> ReadExactlyAsync(NetworkStream stream, int count)
    {
        var buffer = new byte[count];
        await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(Bound);
        return buffer;
    }

    [Fact]
    public async Task A_broker_the_plugin_names_receives_the_credentials_the_plugin_supplied()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            await using var connection = Open(
                new MqttConnectionOptions(Role: "bridge", Host: "127.0.0.1", Port: port, Username: "plugin-user", Password: "plugin-pass"));

            await connection.ConnectAsync(CancellationToken.None);

            var connect = await ReadConnectPacketAsync(listener);
            connect.Should().Contain("plugin-user").And.Contain("plugin-pass");
        }
        finally
        {
            listener.Stop();
        }
    }
}
