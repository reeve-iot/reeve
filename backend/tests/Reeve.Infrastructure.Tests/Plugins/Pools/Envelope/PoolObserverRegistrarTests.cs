using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Cluster;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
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

    private readonly CountingClock clock = new();
    private readonly Reeve.Infrastructure.Automations.AutomationTriggerReloader reloader = new();
    private readonly List<ConnectedPool> connected = [];
    private readonly EndedCapture capture = new();
    private readonly RecordedRemovals removals = new();
    private readonly List<string> known = [];
    private readonly PoolHostObservers observers;
    private readonly ScriptedReplicas replicas = new();
    private readonly IReplicaPhase phase = Substitute.For<IReplicaPhase>();
    private readonly Dictionary<string, DateTimeOffset> connectedSince = [];
    private TaskCompletionSource connection = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PoolObserverRegistrarTests()
    {
        observers = new PoolHostObservers(() => [capture], "replica-1", TimeProvider.System, NullLoggerFactory.Instance);
        phase.Current.Returns(ReplicaPhase.Serving);
    }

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
    public async Task A_registration_that_succeeded_asks_the_trigger_host_for_a_sync_and_one_that_failed_does_not()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        using var syncs = reloader.SubscribeSyncRequests();
        registry.Register(Arg.Any<BackendRegistration>()).Returns(Task.FromException(new InvalidOperationException("gateway gone")));

        await registrar.RoundAsync(CancellationToken.None);

        syncs.TryTake().Should().BeFalse("the pool does not know this replica yet, so an arm now would fire into nothing");

        registry.Register(Arg.Any<BackendRegistration>()).Returns(Task.CompletedTask);
        await registrar.RoundAsync(CancellationToken.None);

        syncs.TryTake().Should().BeTrue();
    }

    [Fact]
    public async Task A_registration_names_the_incarnation_of_the_process()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");

        await Registrar(() => null).RoundAsync(CancellationToken.None);

        Registrations(registry).Single().Incarnation.Should().NotBeNullOrEmpty();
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
    public async Task A_pool_that_is_not_connected_for_a_while_keeps_its_observer_and_what_the_observer_mirrors()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        await registrar.RoundAsync(CancellationToken.None);
        var before = observers.For("garage");

        connected.Clear();
        await registrar.RoundAsync(CancellationToken.None);
        capture.Ended!.Value.IsCancellationRequested.Should().BeFalse();
        connected.Add(pool);
        await registrar.RoundAsync(CancellationToken.None);

        observers.For("garage").Should().BeSameAs(before);
        before.ReplicaId.Should().Be(PoolHostObservers.IdOf("replica-1", "garage"));
        PoolHostObservers.IdOf("replica-2", "garage").Should().NotBe(before.ReplicaId);
        capture.Ended!.Value.IsCancellationRequested.Should().BeFalse();
        pool.Client.DidNotReceive().DeleteObjectReference<IPoolHostObserver>(Arg.Any<IPoolHostObserver>());
    }

    [Fact]
    public async Task A_pool_that_leaves_the_client_set_loses_its_observer_and_its_reference_is_deleted()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        await registrar.RoundAsync(CancellationToken.None);
        var first = observers.For("garage");

        connected.Clear();
        known.Clear();
        await registrar.RoundAsync(CancellationToken.None);

        capture.Ended!.Value.IsCancellationRequested.Should().BeTrue();
        observers.For("garage").Should().NotBeSameAs(first);
        pool.Client.Received(1).DeleteObjectReference<IPoolHostObserver>(Arg.Any<IPoolHostObserver>());
    }

    [Fact]
    public async Task A_pool_client_the_replica_drops_is_first_told_to_unregister_this_replica_and_a_client_it_never_registered_through_is_left_alone()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);
        await registrar.StartAsync(CancellationToken.None);
        await registrar.RoundAsync(CancellationToken.None);

        await removals.Remove("garage", pool.Client);
        await removals.Remove("garage", Substitute.For<IClusterClient>());
        await removals.Remove("orchard", pool.Client);
        await registrar.StopAsync(CancellationToken.None);

        await registry.Received(1).Unregister("replica-1");
    }

    [Fact]
    public async Task A_pool_that_does_not_answer_the_unregistration_does_not_hold_the_removal_of_its_client_beyond_the_deadline()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        registry.Unregister(Arg.Any<string>()).Returns(new TaskCompletionSource().Task);
        var registrar = Registrar(() => null);
        await registrar.StartAsync(CancellationToken.None);
        await registrar.RoundAsync(CancellationToken.None);

        var removing = removals.Remove("garage", pool.Client);
        removing.IsCompleted.Should().BeFalse();
        clock.Advance(PoolObserverRegistrar.UnregisterDeadline);
        await removing.WaitAsync(Guard);
        await registrar.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_replica_that_does_not_serve_registers_nothing()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var registrar = Registrar(() => null);

        phase.Current.Returns(ReplicaPhase.Draining);
        await registrar.RoundAsync(CancellationToken.None);

        observers.Pools.Should().BeEmpty();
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
    public async Task A_registration_made_over_an_earlier_connection_of_the_client_no_longer_counts_until_the_next_round_registers_again()
    {
        var pool = Pool("garage");
        RegistryOf(pool.Client, "garage");
        connectedSince["garage"] = clock.GetUtcNow();
        var registrar = Registrar(() => null);
        await registrar.RoundAsync(CancellationToken.None);
        await registrar.WhenRegisteredAsync("garage", CancellationToken.None).WaitAsync(Guard);
        registrar.IsRegistered("garage").Should().BeTrue();

        clock.Advance(TimeSpan.FromMinutes(1));
        connectedSince["garage"] = clock.GetUtcNow();
        var waiting = registrar.WhenRegisteredAsync("garage", CancellationToken.None);

        waiting.IsCompleted.Should().BeFalse("the pool silo restarted and its registry is empty until this replica registers again");
        registrar.IsRegistered("garage").Should().BeFalse();
        await registrar.RoundAsync(CancellationToken.None);
        await waiting.WaitAsync(Guard);
        registrar.IsRegistered("garage").Should().BeTrue();
    }

    [Fact]
    public async Task Registering_now_returns_only_once_the_pool_has_the_registration_even_when_its_registry_is_not_yet_known_to_the_client()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var attempts = 0;
        var timersAtAttempt = 0;
        registry.Register(Arg.Any<BackendRegistration>()).Returns(_ =>
        {
            timersAtAttempt = clock.TimersCreated;
            return Interlocked.Increment(ref attempts) < 3
                ? Task.FromException(new InvalidOperationException("Could not find an implementation for interface"))
                : Task.CompletedTask;
        });
        var registrar = Registrar(() => null);

        var registering = registrar.RegisterNowAsync(CancellationToken.None);
        await Until(() => clock.TimersCreated > timersAtAttempt);
        registering.IsCompleted.Should().BeFalse("the first attempt failed, so this replica is not registered");
        clock.Advance(PoolObserverRegistrar.RetryAfterFailure);
        await Until(() => attempts == 2 && clock.TimersCreated > timersAtAttempt);
        registering.IsCompleted.Should().BeFalse();
        clock.Advance(PoolObserverRegistrar.RetryAfterFailure);

        await registering.WaitAsync(Guard);
        registrar.IsRegistered("garage").Should().BeTrue();
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task The_background_service_tries_again_soon_after_a_failed_registration_instead_of_waiting_for_the_interval()
    {
        var pool = Pool("garage");
        var registry = RegistryOf(pool.Client, "garage");
        var attempts = 0;
        var timersAtAttempt = 0;
        registry.Register(Arg.Any<BackendRegistration>()).Returns(_ =>
        {
            timersAtAttempt = clock.TimersCreated;
            return Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new InvalidOperationException("Could not find an implementation for interface"))
                : Task.CompletedTask;
        });
        var registrar = Registrar(() => null);

        await registrar.StartAsync(CancellationToken.None);
        await Until(() => attempts == 1 && clock.TimersCreated > timersAtAttempt);
        clock.Advance(PoolObserverRegistrar.RetryAfterFailure);
        await Until(() => registrar.IsRegistered("garage"));

        attempts.Should().Be(2);
        await registrar.StopAsync(CancellationToken.None);
    }

    private static async Task Until(Func<bool> condition)
    {
        using var guard = new CancellationTokenSource(Guard);
        while (!condition())
        {
            await Task.Yield();
            guard.Token.ThrowIfCancellationRequested();
        }
    }

    private sealed class CountingClock : FakeTimeProvider
    {
        private int timers;

        public int TimersCreated => Volatile.Read(ref timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref timers);
            return base.CreateTimer(callback, state, dueTime, period);
        }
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

    [Fact]
    public async Task A_replica_that_left_is_unregistered_from_every_connected_pool_once()
    {
        var garage = RegistryOf(Pool("garage").Client, "garage");
        var orchard = RegistryOf(Pool("orchard").Client, "orchard");
        using var registrar = Registrar(() => null);
        replicas.Become("replica-2", "replica-3");
        await registrar.StartAsync(CancellationToken.None);

        replicas.Become("replica-3");
        replicas.Become("replica-3");
        replicas.Become();
        await Until(() => Unregistrations(orchard).Count == 2 && Unregistrations(garage).Count == 2);
        await registrar.StopAsync(CancellationToken.None);

        Unregistrations(garage).Should().Equal("replica-2", "replica-3");
        Unregistrations(orchard).Should().Equal("replica-2", "replica-3");
    }

    [Fact]
    public async Task A_replica_this_process_never_saw_active_is_left_alone()
    {
        var registry = RegistryOf(Pool("garage").Client, "garage");
        await registry.Register(new BackendRegistration("replica-new", null, Substitute.For<IPoolHostObserver>()));
        using var registrar = Registrar(() => null);
        replicas.Become("replica-2");
        await registrar.StartAsync(CancellationToken.None);

        replicas.Become();
        await Until(() => Unregistrations(registry).Count > 0);
        await registrar.StopAsync(CancellationToken.None);

        Unregistrations(registry).Should().Equal("replica-2");
    }

    private static List<string> Unregistrations(IHostRegistryGrain registry) =>
        [.. registry.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Unregister)).Select(call => (string)call.GetArguments()[0]!)];

    private static List<BackendRegistration> Registrations(IHostRegistryGrain registry) =>
        [.. registry.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IHostRegistryGrain.Register)).Select(call => (BackendRegistration)call.GetArguments()[0]!)];

    private ConnectedPool Pool(string poolId)
    {
        var pool = new ConnectedPool(poolId, Substitute.For<IClusterClient>());
        connected.Add(pool);
        known.Add(poolId);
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
        roster.Known().Returns(_ => (IReadOnlySet<string>)known.ToHashSet());
        roster.SinceOf(Arg.Any<string>()).Returns(call => connectedSince.TryGetValue(call.Arg<string>(), out var since) ? since : (DateTimeOffset?)null);
        roster.NextConnectionAsync(Arg.Any<CancellationToken>()).Returns(call => connection.Task.WaitAsync(call.Arg<CancellationToken>()));
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-1");
        return new PoolObserverRegistrar(roster, removals, observers, identity, new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(identity), reloader, egress, phase, replicas, clock, NullLogger<PoolObserverRegistrar>.Instance);
    }

    private sealed class ScriptedReplicas : IBackendReplicas
    {
        public event Action? Changed;

        public ReplicaInfo Self { get; } = Replica("replica-1");

        public IReadOnlyList<ReplicaInfo> Active { get; private set; } = [Replica("replica-1")];

        public void Become(params string[] others)
        {
            Active = [Self, .. others.Select(Replica)];
            Changed?.Invoke();
        }

        private static ReplicaInfo Replica(string id) => new(id, "1.0.0", "127.0.0.1", DateTimeOffset.UnixEpoch);
    }

    private sealed class EndedCapture : IPoolHostEndpoints
    {
        public CancellationToken? Ended { get; private set; }

        public void Register(Reeve.PluginHost.Protocol.Session.IPoolHandlers session, PoolReplicaId replicaId) => Ended = session.Ended;
    }
}

internal sealed class RecordedRemovals : IPoolClientRemovals
{
    private readonly List<Func<string, IClusterClient, Task>> handlers = [];

    public void BeforeRemoval(Func<string, IClusterClient, Task> handler) => handlers.Add(handler);

    public Task Remove(string poolId, IClusterClient client) => Task.WhenAll(handlers.Select(handler => handler(poolId, client)));
}
