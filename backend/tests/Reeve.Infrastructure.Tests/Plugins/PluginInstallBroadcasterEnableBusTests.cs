using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstallBroadcasterEnableBusTests
{
    private static PluginInstallBroadcaster Build(
        FakeClusterBus bus,
        IReplicaIdentity identity,
        IClusterMutexProvider? lockProvider = null,
        IPluginInstallActivator? activator = null,
        IWasmRegistryReconciler? reconciler = null)
    {
        return new PluginInstallBroadcaster(
            replicaIdentity: identity,
            lockProvider: lockProvider ?? Substitute.For<IClusterMutexProvider>(),
            activator: activator ?? Substitute.For<IPluginInstallActivator>(),
            logger: NullLogger<PluginInstallBroadcaster>.Instance,
            reconciler: reconciler,
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            clusterBus: bus,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight());
    }

    [Fact]
    public async Task PublishAsync_routes_to_plugin_install_channel()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var bus = new FakeClusterBus();
        var broadcaster = Build(bus, identity);

        var installEvent = new PluginInstallEvent("repo-id", "my.plugin", "1.0.0", "Block", "replica-A");
        await broadcaster.PublishAsync(installEvent, CancellationToken.None);

        bus.Published.Should().ContainSingle()
            .Which.Channel.Should().Be(ClusterChannels.PluginInstall);
    }
}
