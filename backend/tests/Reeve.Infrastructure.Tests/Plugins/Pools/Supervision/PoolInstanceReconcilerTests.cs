using System.Collections.Frozen;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class PoolInstanceReconcilerTests
{
    private const string PoolId = "pool-a";
    private const string Type = "fixture.plugin";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly Guid instance = Guid.NewGuid();
    private readonly FakeTimeProvider clock = new();
    private readonly FakeSupervisors supervisors = new();
    private readonly FakeApplies applies = new();
    private readonly FakeSink sink = new();
    private readonly FakeLossAlerts lossAlerts = new();
    private readonly FakeRegistrations registrations = new();
    private readonly FakeRoster roster = new(PoolId);
    private readonly CollectedLog log = new();
    private readonly PoolEnsureSignal signal = new();
    private readonly PooledBindings bindings = new();
    private readonly FixedPluginConfig config = new();
    private readonly PluginRegistry registry = new(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
    private readonly PooledProxies proxies;

    public PoolInstanceReconcilerTests()
    {
        proxies = new PooledProxies(registry, () => throw new InvalidOperationException(), config, TimeProvider.System);
    }

    private PoolInstanceReconciler Reconciler()
    {
        var observers = new PoolHostObservers(() => [], "replica-a", clock, NullLoggerFactory.Instance);
        return new(roster, supervisors, applies, registrations, config, proxies, sink, lossAlerts, signal, new PoolViewerCutoff(() => bindings, () => observers, clock), clock, log);
    }

    private static InstanceState Failed(string code) => new InstanceState.Failed(new Fault(code, "failed", new Dictionary<string, string>()));

    private PoolObserved Shows(string poolId, InstanceState? state, long sequence)
    {
        var observed = new PoolObserved("build", state is null ? [] : [new ObservedInstance(instance, 0, state)], ObservationStamps.At(sequence));
        supervisors.ObservedBy[poolId] = observed;
        proxies.Apply(poolId, observed);
        return observed;
    }

    [Fact]
    public async Task A_pass_applies_every_connected_pool_after_its_observer_is_registered_there()
    {
        roster.Add("pool-b");

        await Reconciler().PassAsync(CancellationToken.None);

        registrations.Waited.Should().BeEquivalentTo(PoolId, "pool-b");
        applies.Asked.Should().BeEquivalentTo(PoolId, "pool-b");
        supervisors.Observed.Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_that_has_not_read_the_configuration_applies_nothing()
    {
        config.Value = null;
        await Reconciler().PassAsync(CancellationToken.None);

        applies.Asked.Should().BeEmpty();
        sink.Lost.Should().BeEmpty();
    }

    [Fact]
    public async Task A_settle_read_observes_only_the_pools_that_list_an_instance_starting_or_stopping_and_applies_no_set()
    {
        roster.Add("pool-b");
        proxies.Apply(PoolId, new PoolObserved("build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.Fixed));
        proxies.Apply("pool-b", new PoolObserved("build", [new ObservedInstance(Guid.NewGuid(), 0, new InstanceState.Stopped())], ObservationStamps.Fixed));
        var settled = new PoolObserved("build", [new ObservedInstance(instance, 0, Failed(InstanceFaults.StartFailed))], ObservationStamps.Fixed);
        supervisors.ObservedBy[PoolId] = settled;
        var reconciler = Reconciler();

        await reconciler.SettleAsync(CancellationToken.None);
        await reconciler.SettleAsync(CancellationToken.None);

        supervisors.Observed.Should().Equal(PoolId);
        applies.Asked.Should().BeEmpty();
        sink.Applied.Should().ContainSingle().Which.Should().BeSameAs(settled);
        proxies.Settling(ConnectedPools.Of(PoolId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pass_hands_the_applier_the_pools_this_replica_knows_so_that_it_forgets_the_order_of_the_others()
    {
        await Reconciler().PassAsync(CancellationToken.None);

        sink.Retained.Should().ContainSingle().Which.Should().BeEquivalentTo([PoolId, "pool-unreachable"]);
    }

    [Fact]
    public async Task An_instance_held_back_until_it_has_left_its_old_pool_asks_for_a_pass_once_the_old_pool_is_free_of_it()
    {
        roster.Add("pool-b");
        applies.Answers["pool-b"] = new PoolApplied.Observed(new PoolObserved("build", [], ObservationStamps.Fixed), [], [], [instance]);
        Shows(PoolId, new InstanceState.Stopping(), 1);
        var reconciler = Reconciler();
        await reconciler.PassAsync(CancellationToken.None);
        using var waiting = new CancellationTokenSource(Guard);
        var asked = signal.WaitAsync(waiting.Token);
        await reconciler.SettleAsync(CancellationToken.None);
        asked.IsCompleted.Should().BeFalse("the old pool still reports the copy stopping");

        Shows(PoolId, new InstanceState.Stopped(), 2);
        await reconciler.SettleAsync(CancellationToken.None);

        await asked;
    }

    [Fact]
    public async Task The_viewers_of_a_pool_that_has_no_connection_for_two_minutes_are_ended_and_those_of_a_connected_pool_are_kept()
    {
        roster.Lost = PoolId;
        roster.Add("pool-b");
        var lost = Viewer(PoolId);
        var kept = Viewer("pool-b");
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        clock.Advance(PoolViewerCutoff.Grace - TimeSpan.FromSeconds(1));
        await reconciler.PassAsync(CancellationToken.None);
        lost.Ended.IsCancellationRequested.Should().BeFalse();
        clock.Advance(TimeSpan.FromSeconds(1));
        await reconciler.PassAsync(CancellationToken.None);

        lost.Ended.IsCancellationRequested.Should().BeTrue();
        kept.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_that_returned_within_two_minutes_starts_its_grace_anew_when_it_is_lost_again()
    {
        var viewer = Viewer(PoolId);
        var reconciler = Reconciler();
        roster.Lost = PoolId;
        await reconciler.PassAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(90));
        roster.Lost = null;
        await reconciler.PassAsync(CancellationToken.None);
        roster.Lost = PoolId;
        await reconciler.PassAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(90));
        await reconciler.PassAsync(CancellationToken.None);

        viewer.Ended.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task A_periodic_pass_keeps_every_connected_pool_and_takes_over_what_it_shows()
    {
        roster.Add("pool-b");

        await Reconciler().KeepAsync(CancellationToken.None);

        applies.Asked.Should().BeEquivalentTo(PoolId, "pool-b");
        applies.Kept.Should().Equal(true, true);
        registrations.Waited.Should().BeEquivalentTo(PoolId, "pool-b");
    }

    private PooledBinding Viewer(string poolId)
    {
        var binding = new PooledBinding(PooledBindingKind.Viewer, Type, instance, PoolHostObservers.IdOf("replica-a", poolId), Substitute.For<IPluginHostServices>());
        bindings.Bind(binding);
        return binding;
    }

    [Fact]
    public async Task The_pools_with_an_open_not_connected_alert_are_handed_to_the_applier_on_every_pass()
    {
        lossAlerts.Open = new HashSet<string> { PoolId };
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        lossAlerts.Open = new HashSet<string>();
        await reconciler.PassAsync(CancellationToken.None);

        sink.Lost.Should().HaveCount(2);
        sink.Lost[0].Should().Equal(PoolId);
        sink.Lost[1].Should().BeEmpty();
    }

    [Fact]
    public async Task An_alert_that_cannot_be_read_hands_nothing_over_and_the_pass_still_applies_the_pool()
    {
        lossAlerts.Unreadable = true;

        await Reconciler().PassAsync(CancellationToken.None);

        sink.Lost.Should().BeEmpty();
        applies.Asked.Should().Equal(PoolId);
        log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task An_apply_that_does_not_answer_ends_at_its_deadline_and_the_next_pass_asks_again()
    {
        applies.Hang = true;
        var reconciler = Reconciler();

        var pass = reconciler.PassAsync(CancellationToken.None);
        clock.Advance(PoolInstanceReconciler.EnsureDeadline);
        await pass.WaitAsync(Guard);
        applies.Hang = false;
        await reconciler.PassAsync(CancellationToken.None);

        applies.Asked.Should().Equal(PoolId, PoolId);
        log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().ContainSingle();
    }

    [Fact]
    public async Task A_pool_whose_apply_keeps_failing_for_one_reason_is_logged_once_until_it_succeeded_again_and_does_not_hold_up_the_others()
    {
        roster.Add("pool-b");
        applies.Failing.Add(PoolId);
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);
        log.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(1);
        applies.Failing.Clear();
        await reconciler.PassAsync(CancellationToken.None);
        applies.Failing.Add(PoolId);
        await reconciler.PassAsync(CancellationToken.None);

        log.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(2);
        applies.Asked.Count(poolId => poolId == "pool-b").Should().Be(4);
    }

    [Fact]
    public async Task The_loop_keeps_the_pool_every_thirty_seconds_and_applies_it_when_a_change_is_signalled()
    {
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await applies.WaitForAsync(1).WaitAsync(Guard);

            clock.Advance(SupervisorTimings.EnsureInterval);
            await applies.WaitForAsync(2).WaitAsync(Guard);
            signal.Notify();
            await applies.WaitForAsync(3).WaitAsync(Guard);

            applies.Asked.Should().HaveCount(3);
            applies.Kept.Should().Equal(false, true, false);
            roster.Waiters.Should().Be(1, "one waiter for the next connection lasts across the turns of the loop");
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_pool_that_connects_again_is_applied_at_once_without_waiting_for_the_thirty_second_tick()
    {
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await applies.WaitForAsync(1).WaitAsync(Guard);

            roster.Connect();
            await applies.WaitForAsync(2).WaitAsync(Guard);

            applies.Asked.Should().HaveCount(2);
            applies.Kept.Should().Equal(false, false);
            roster.Waiters.Should().Be(2, "the loop waits for the connection after the one it took");
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task An_ensure_that_is_asked_for_runs_before_the_thirty_second_tick()
    {
        var services = new ServiceCollection()
            .AddSingleton<IPooledInstances>(new PooledInstances(config, registry, proxies, signal, applies, Substitute.For<IPoolOperations>(), () => Reeve.Tests.Shared.NoPoolClients.Instance, clock, NullLogger<PooledInstances>.Instance))
            .BuildServiceProvider();
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await applies.WaitForAsync(1).WaitAsync(Guard);

            PooledEnsureTrigger.Ask(services);
            await applies.WaitForAsync(2).WaitAsync(Guard);
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task While_an_instance_is_starting_the_loop_reads_its_pool_every_second_and_not_once_it_settled()
    {
        Shows(PoolId, new InstanceState.Starting(), 1);
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await applies.WaitForAsync(1).WaitAsync(Guard);
            var read = supervisors.NextAsync();
            while (!read.IsCompleted)
            {
                clock.Advance(PoolInstanceReconciler.SettleInterval);
                await Task.Yield();
            }

            await read.WaitAsync(Guard);
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }

        supervisors.Observed.Should().AllBe(PoolId);
    }

    private sealed class FakeApplies : IPoolApplies
    {
        private readonly Lock gate = new();
        private readonly List<string> asked = [];
        private readonly List<bool> kept = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

        public Dictionary<string, PoolApplied> Answers { get; } = [];

        public HashSet<string> Failing { get; } = [];

        public bool Hang { get; set; }

        public IReadOnlyList<string> Asked
        {
            get
            {
                lock (gate)
                {
                    return [.. asked];
                }
            }
        }

        public IReadOnlyList<bool> Kept
        {
            get
            {
                lock (gate)
                {
                    return [.. kept];
                }
            }
        }

        public Task WaitForAsync(int count)
        {
            lock (gate)
            {
                if (asked.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task;
            }
        }

        public Task<PoolApplied> ApplyAsync(string poolId, CancellationToken cancellationToken) => AnswerAsync(poolId, false, cancellationToken);

        public Task<PoolApplied> KeepAsync(string poolId, CancellationToken cancellationToken) => AnswerAsync(poolId, true, cancellationToken);

        private async Task<PoolApplied> AnswerAsync(string poolId, bool keep, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                kept.Add(keep);
                asked.Add(poolId);
                foreach (var entry in waiting.Where(entry => asked.Count >= entry.Count).ToList())
                {
                    waiting.Remove(entry);
                    entry.Signal.TrySetResult();
                }
            }

            if (Hang)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return Failing.Contains(poolId)
                ? throw new InvalidOperationException("The database is away.")
                : Answers.GetValueOrDefault(poolId) ?? new PoolApplied.Observed(new PoolObserved("build", [], ObservationStamps.Fixed), [], [], []);
        }
    }

    private sealed class FakeSupervisors : IPoolSupervisors
    {
        private readonly Lock gate = new();
        private readonly List<string> observed = [];
        private readonly TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Dictionary<string, PoolObserved> ObservedBy { get; } = [];

        public IReadOnlyList<string> Observed
        {
            get
            {
                lock (gate)
                {
                    return [.. observed];
                }
            }
        }

        public Task NextAsync() => next.Task;

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> SweepAsync(ConnectedPool pool, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only the grain of the pool sweeps.");

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                observed.Add(pool.PoolId);
            }

            next.TrySetResult();
            return Task.FromResult(ObservedBy[pool.PoolId]);
        }

        public Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only the grain of the pool sends a set.");

        public Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The reconciler operates nothing.");
    }

    private sealed class FakeSink : IPoolObservationSink
    {
        private readonly List<PoolObserved> applied = [];

        public IReadOnlyList<PoolObserved> Applied
        {
            get
            {
                lock (applied)
                {
                    return [.. applied];
                }
            }
        }

        public List<IReadOnlyList<RefusedInstance>> Refused { get; } = [];

        public void Apply(string poolId, PoolObserved observed)
        {
            lock (applied)
            {
                applied.Add(observed);
            }
        }

        public void Refuse(string poolId, IReadOnlyList<RefusedInstance> refused) => Refused.Add(refused);

        public List<IReadOnlySet<string>> Lost { get; } = [];

        public void Lose(IReadOnlySet<string> poolIds) => Lost.Add(poolIds);

        public List<IReadOnlySet<string>> Retained { get; } = [];

        public void Retain(IReadOnlySet<string> known) => Retained.Add(known);
    }

    private sealed class FakeLossAlerts : IPoolLossAlerts
    {
        public IReadOnlySet<string> Open { get; set; } = new HashSet<string>();

        public bool Unreadable { get; set; }

        public Task<IReadOnlySet<string>> OpenAsync(CancellationToken cancellationToken) =>
            Unreadable ? throw new InvalidOperationException("The alerts are unreadable.") : Task.FromResult(Open);
    }

    private sealed class FakeRegistrations : IPoolObserverRegistrations
    {
        public List<string> Waited { get; } = [];

        public Task WhenRegisteredAsync(string poolId, CancellationToken cancellationToken)
        {
            Waited.Add(poolId);
            return Task.CompletedTask;
        }

        public Task RegisterNowAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeRoster(params string[] poolIds) : IPoolClientRoster
    {
        public DateTimeOffset? SinceOf(string poolId) => null;

        private readonly List<ConnectedPool> pools = [.. poolIds.Select(poolId => new ConnectedPool(poolId, Substitute.For<IClusterClient>()))];

        public void Add(string poolId) => pools.Add(new ConnectedPool(poolId, Substitute.For<IClusterClient>()));

        public string? Lost { get; set; }

        public IReadOnlyList<ConnectedPool> Connected() => [.. pools.Where(pool => pool.PoolId != Lost)];

        public IReadOnlySet<string> Known() => new HashSet<string>([.. poolIds, "pool-unreachable"]);

        private TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Waiters { get; private set; }

        public void Connect() => Interlocked.Exchange(ref next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        public Task NextConnectionAsync(CancellationToken cancellationToken)
        {
            Waiters++;
            return Volatile.Read(ref next).Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class CollectedLog : ILogger<PoolInstanceReconciler>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (entries)
                {
                    return [.. entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (entries)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
