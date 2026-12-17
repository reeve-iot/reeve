using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Envelope;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolObserverRegistrarTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private readonly FakeTimeProvider clock = new();
    private readonly List<ConnectedPool> connected = [];
    private readonly PoolHostObservers observers = new(() => [], "replica-1", TimeProvider.System, NullLoggerFactory.Instance);
    private readonly IReplicaPhase phase = Substitute.For<IReplicaPhase>();
    private readonly ISafeModeState safeMode = Substitute.For<ISafeModeState>();
    private TaskCompletionSource connection = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PoolObserverRegistrarTests() => phase.Current.Returns(ReplicaPhase.Serving);

    [Fact]
    public async Task Every_connected_pool_gets_the_observer_of_this_replica_with_its_replica_id_and_egress_proxy_address()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");

        await Registrar(() => ("proxy.example", 1080)).RoundAsync(CancellationToken.None);

        var registration = Registrations(registry).Should().ContainSingle().Subject;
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

        Registrations(registry).Select(registration => registration.EgressProxyAddress).Should().Equal(null, "[fd00::1]:1080");
    }

    [Fact]
    public async Task The_observer_reference_is_made_once_per_client_and_kept_when_a_registration_fails()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        registry.Register(Arg.Any<BackendRegistration>()).Returns(Task.FromException(new InvalidOperationException("gateway gone")));

        await registrar.RoundAsync(CancellationToken.None);
        registry.Register(Arg.Any<BackendRegistration>()).Returns(Task.CompletedTask);
        await registrar.RoundAsync(CancellationToken.None);
        await registrar.RoundAsync(CancellationToken.None);

        pool.Client.Received(1).CreateObjectReference<IPoolHostObserver>(Arg.Any<IGrainObserver>());
        Registrations(registry).Should().HaveCount(3);
    }

    [Fact]
    public async Task The_background_service_registers_at_start_once_per_interval_and_at_once_when_a_client_connects()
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
        var next = connection;
        connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        next.SetResult();
        await registered.WaitAsync(Guard);
        await registrar.StopAsync(CancellationToken.None);

        Registrations(registry).Should().HaveCount(3);
    }

    [Fact]
    public async Task A_pool_whose_registration_never_answers_neither_starves_the_others_nor_outlives_the_interval()
    {
        var stuck = Pool("garage");
        var healthy = Pool("orchard");
        var stuckRegistry = RegistryOf(stuck.Client, "garage");
        stuckRegistry.Register(Arg.Any<BackendRegistration>()).Returns(new TaskCompletionSource().Task);
        var healthyRegistry = RegistryOf(healthy.Client, "orchard");
        using var registered = new SemaphoreSlim(0);
        healthyRegistry.Register(Arg.Any<BackendRegistration>()).Returns(_ =>
        {
            registered.Release();
            return Task.CompletedTask;
        });
        var round = Registrar(() => null).RoundAsync(CancellationToken.None);

        await registered.WaitAsync(Guard);
        round.IsCompleted.Should().BeFalse();
        clock.Advance(HostRegistryTimings.RegisterInterval);
        await round.WaitAsync(Guard);

        Registrations(stuckRegistry).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_pool_that_is_not_connected_for_a_while_keeps_the_replica_id_of_its_observer()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        await registrar.RoundAsync(CancellationToken.None);
        var before = observers.For("garage").ReplicaId;

        connected.Clear();
        await registrar.RoundAsync(CancellationToken.None);
        connected.Add(pool);
        await registrar.RoundAsync(CancellationToken.None);

        observers.For("garage").ReplicaId.Should().Be(before);
        before.Should().Be(PoolHostObservers.IdOf("replica-1", "garage"));
        PoolHostObservers.IdOf("replica-2", "garage").Should().NotBe(before);
    }

    [Fact]
    public async Task A_pool_that_is_no_longer_connected_loses_its_observer_and_its_reference_is_deleted()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        await registrar.RoundAsync(CancellationToken.None);
        var first = observers.For("garage");

        connected.Clear();
        await registrar.RoundAsync(CancellationToken.None);

        observers.For("garage").Should().NotBeSameAs(first);
        pool.Client.Received(1).DeleteObjectReference<IPoolHostObserver>(Arg.Any<IPoolHostObserver>());
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_or_is_in_safe_mode_registers_nothing()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);

        phase.Current.Returns(ReplicaPhase.Draining);
        await registrar.RoundAsync(CancellationToken.None);
        phase.Current.Returns(ReplicaPhase.Serving);
        safeMode.IsActive.Returns(true);
        await registrar.RoundAsync(CancellationToken.None);

        Registrations(registry).Should().BeEmpty();
    }

    [Fact]
    public async Task A_caller_can_wait_for_the_registration_with_a_pool()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        var waiting = registrar.WhenRegisteredAsync("garage", CancellationToken.None);

        waiting.IsCompleted.Should().BeFalse();
        await registrar.RoundAsync(CancellationToken.None);

        await waiting.WaitAsync(Guard);
    }

    [Fact]
    public async Task Rounds_that_overlap_register_one_after_the_other()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => registrar.RoundAsync(CancellationToken.None)));

        Registrations(registry).Should().HaveCount(5);
        pool.Client.Received(1).CreateObjectReference<IPoolHostObserver>(Arg.Any<IGrainObserver>());
    }

    private static List<BackendRegistration> Registrations(IHostRegistryGrain registry) =>
        [.. registry.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Register)).Select(call => (BackendRegistration)call.GetArguments()[0]!)];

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
        roster.NextConnectionAsync(Arg.Any<CancellationToken>()).Returns(call => connection.Task.WaitAsync(call.Arg<CancellationToken>()));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-1");
        return new PoolObserverRegistrar(roster, observers, identity, egress, phase, safeMode, clock, NullLogger<PoolObserverRegistrar>.Instance);
    }
}
