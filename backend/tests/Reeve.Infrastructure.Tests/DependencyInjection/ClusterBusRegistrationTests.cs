using System;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins.Mqtt;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.DependencyInjection;

public sealed class ClusterBusRegistrationTests
{
    [Fact]
    public void IClusterBus_resolves_to_the_singleton_RedisClusterBus_without_a_live_broker()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddSingleton<IReplicaIdentity>(new ReplicaIdentity("replica-a"));
        services.AddClusterBus();

        using var sp = services.BuildServiceProvider();
        var a = sp.GetService<IClusterBus>();
        var b = sp.GetService<IClusterBus>();

        a.Should().NotBeNull().And.BeOfType<RedisClusterBus>();
        a.Should().BeSameAs(b, "the bus is a singleton so all owners share one subscription set");
    }

    [Fact]
    public void A_container_without_a_multiplexer_cannot_build_the_bus()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IReplicaIdentity>(new ReplicaIdentity("replica-a"));
        services.AddClusterBus();

        using var sp = services.BuildServiceProvider();
        var resolve = () => sp.GetRequiredService<IClusterBus>();

        resolve.Should().Throw<InvalidOperationException>(
            "a bus that silently published nothing would disable cross-replica fan-out");
    }
}
