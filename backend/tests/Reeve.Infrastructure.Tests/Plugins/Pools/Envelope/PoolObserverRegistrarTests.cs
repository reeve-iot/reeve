using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolObserverRegistrarTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider clock = new();
    private readonly List<ConnectedPool> connected = [];
    private readonly PoolHostObservers observers = new(() => [], TimeProvider.System, NullLoggerFactory.Instance);

    [Fact]
    public async Task Every_connected_pool_gets_the_observer_of_this_replica_with_its_replica_id_and_egress_proxy_address()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => ("proxy.example", 1080));

        await registrar.RoundAsync(CancellationToken.None);

        var registration = registry.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Register)).GetArguments()[0].Should().BeOfType<BackendRegistration>().Subject;
        registration.ReplicaId.Should().Be("replica-1");
        registration.EgressProxyAddress.Should().Be("proxy.example:1080");
        registration.Observer.Should().NotBeNull();
    }

    [Fact]
    public async Task A_replica_without_an_egress_proxy_registers_without_an_address_and_an_ipv6_host_is_bracketed()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");

        await Registrar(() => null).RoundAsync(CancellationToken.None);
        await Registrar(() => ("fd00::1", 1080)).RoundAsync(CancellationToken.None);

        var addresses = registry.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Register)).Select(call => ((BackendRegistration)call.GetArguments()[0]!).EgressProxyAddress).ToList();
        addresses.Should().Equal(null, "[fd00::1]:1080");
    }

    [Fact]
    public async Task The_observer_reference_is_made_once_per_client_and_registered_again_every_round()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);

        await registrar.RoundAsync(CancellationToken.None);
        await registrar.RoundAsync(CancellationToken.None);

        pool.Client.Received(1).CreateObjectReference<IPoolHostObserver>(Arg.Any<IGrainObserver>());
        registry.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Register)).Should().Be(2);
    }

    [Fact]
    public async Task The_background_service_registers_at_start_and_then_once_per_interval()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        using var registered = new SemaphoreSlim(0);
        registry.Register(Arg.Any<BackendRegistration>()).Returns(_ =>
        {
            registered.Release();
            return Task.CompletedTask;
        });
        var registrar = Registrar(() => null);

        await registrar.StartAsync(CancellationToken.None);
        await registered.WaitAsync(Guard);
        clock.Advance(HostRegistryTimings.RegisterInterval);
        await registered.WaitAsync(Guard);
        clock.Advance(HostRegistryTimings.RegisterInterval);
        await registered.WaitAsync(Guard);
        await registrar.StopAsync(CancellationToken.None);

        Registrations(registry).Should().Be(3);
    }

    [Fact]
    public async Task A_pool_whose_registration_fails_does_not_stop_the_others_and_is_tried_again_in_the_next_round()
    {
        var failing = Pool("garage");
        var healthy = Pool("orchard");
        var failingRegistry = RegistryOf(failing.Client, "garage");
        failingRegistry.Register(Arg.Any<BackendRegistration>()).Returns(Task.FromException(new InvalidOperationException("gateway gone")));
        var healthyRegistry = RegistryOf(healthy.Client, "orchard");
        var registrar = Registrar(() => null);

        await registrar.RoundAsync(CancellationToken.None);
        failingRegistry.Register(Arg.Any<BackendRegistration>()).Returns(Task.CompletedTask);
        await registrar.RoundAsync(CancellationToken.None);

        Registrations(failingRegistry).Should().Be(2);
        Registrations(healthyRegistry).Should().Be(2);
    }

    [Fact]
    public async Task A_pool_that_is_no_longer_connected_loses_its_observer()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        await registrar.RoundAsync(CancellationToken.None);
        var first = observers.For("garage");

        connected.Clear();
        await registrar.RoundAsync(CancellationToken.None);

        observers.For("garage").Should().NotBeSameAs(first);
    }

    private static int Registrations(IHostRegistryGrain registry) =>
        registry.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Register));

    private ConnectedPool Pool(string poolId)
    {
        var pool = new ConnectedPool(poolId, Substitute.For<IClusterClient>());
        connected.Add(pool);
        return pool;
    }

    private static IHostRegistryGrain RegistryOf(IClusterClient client, string poolId)
    {
        var registry = Substitute.For<IHostRegistryGrain>();
        registry.Register(Arg.Any<BackendRegistration>()).Returns(Task.CompletedTask);
        client.GetGrain<IHostRegistryGrain>(poolId, null).Returns(registry);
        client.CreateObjectReference<IPoolHostObserver>(Arg.Any<IGrainObserver>()).Returns(Substitute.For<IPoolHostObserver>());
        return registry;
    }

    private PoolObserverRegistrar Registrar(Func<(string Host, int Port)?> egress)
    {
        var roster = Substitute.For<IPoolClientRoster>();
        roster.Connected().Returns(_ => connected.ToList());
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-1");
        return new PoolObserverRegistrar(roster, observers, identity, egress, clock, NullLogger<PoolObserverRegistrar>.Instance);
    }
}
