using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Channel;
using NSubstitute;
using Reeve.Infrastructure.IntegrationTests.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Mqtt;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

internal sealed class BrokerEgressGrant : IMqttEgress, IAsyncDisposable
{
    private readonly ScopedMqttEgress _egress;
    private int _created;

    private BrokerEgressGrant(ScopedMqttEgress egress) => _egress = egress;

    public int CreateCount => Volatile.Read(ref _created);

    public static BrokerEgressGrant Allowing(MosquittoBrokerFixture broker, string pluginTypeId) =>
        Allowing(string.Create(CultureInfo.InvariantCulture, $"{broker.Host}:{broker.Port}"), pluginTypeId);

    public static BrokerEgressGrant Allowing(string hostToken, string pluginTypeId)
    {
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("e2e-replica");
        var allowlist = PluginEgressScope.FromGrant(PluginHostScope.FromTokens([hostToken]));
        return new BrokerEgressGrant(new ScopedMqttEgress(
            replica, Guid.NewGuid(), NullLogger.Instance, HostTlsTrust.None, SoleLeader.Provider(),
            new MqttBrokerScope(allowlist, pluginTypeId), new TestContainerBrokerStream()));
    }

    public static IPluginHostServices HostHolding(IMqttEgress egress)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.ReplicaId.Returns("e2e-replica");
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IMqttEgress>().Returns(egress);
        return host;
    }

    public IMqttConnection CreateMqttConnection(MqttConnectionOptions options)
    {
        var connection = _egress.CreateMqttConnection(options);
        Interlocked.Increment(ref _created);
        return connection;
    }

    public ValueTask DisposeAsync() => _egress.DisposeAsync();

    private sealed class TestContainerBrokerStream : IMqttClientStreamProvider
    {
        public async Task<Stream> ConnectAsync(EndPoint brokerEndPoint, CancellationToken cancellationToken)
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(brokerEndPoint, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }
}
