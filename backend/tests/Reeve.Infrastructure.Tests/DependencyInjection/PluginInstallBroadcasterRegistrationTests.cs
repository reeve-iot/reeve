using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class PluginInstallBroadcasterRegistrationTests
{
    [Fact]
    public async Task Broadcaster_resolved_from_the_container_publishes_on_the_registered_bus()
    {
        var services = new ServiceCollection();
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("r1");
        services.AddSingleton(replica);
        services.AddSingleton(Substitute.For<IClusterMutexProvider>());
        services.AddSingleton(Substitute.For<IPluginInstallActivator>());
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        var bus = new FakeClusterBus();
        services.AddSingleton<IClusterBus>(bus);

        services.AddSingleton(sp => new PluginInstallBroadcaster(
            sp.GetRequiredService<IReplicaIdentity>(),
            sp.GetRequiredService<IClusterMutexProvider>(),
            sp.GetRequiredService<IPluginInstallActivator>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PluginInstallBroadcaster>>(),
            sp.GetRequiredService<IClusterBus>(), activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            installGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight()));
        services.AddSingleton<IPluginInstallPublisher>(sp => sp.GetRequiredService<PluginInstallBroadcaster>());

        using var provider = services.BuildServiceProvider();

        var publisher = provider.GetRequiredService<IPluginInstallPublisher>();
        await publisher.PublishAsync(new PluginInstallEvent("repo", "type", "1.0.0", "Block", "r1"), default);

        bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.PluginInstall);
        provider.GetRequiredService<PluginInstallBroadcaster>().Should().BeSameAs(publisher);
    }
}
