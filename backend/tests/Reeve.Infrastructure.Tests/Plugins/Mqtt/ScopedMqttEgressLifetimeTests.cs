using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions.Mqtt;
using Xunit;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Mqtt;

public sealed class ScopedMqttEgressLifetimeTests
{
    [Fact]
    public async Task Dispose_releases_and_disposes_connections_the_plugin_left_open()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-test");
        var access = new ScopedMqttEgress(identity, Guid.NewGuid(), NullLogger.Instance, HostTlsTrust.None, SoleLeader.Provider(),
            new MqttBrokerScope(PluginEgressScope.FromGrant(PluginHostScope.FromTokens(["broker.local"])), "p.type"),
            Substitute.For<MQTTnet.Channel.IMqttClientStreamProvider>());
        var connection = access.CreateMqttConnection(new MqttConnectionOptions(Role: "test", Host: "broker.local"));

        access.PendingConnections.Should().Be(1);
        await access.DisposeAsync();

        access.PendingConnections.Should().Be(0);
        Action connect = () => connection.ConnectAsync(CancellationToken.None);
        connect.Should().Throw<ObjectDisposedException>();
    }
}
