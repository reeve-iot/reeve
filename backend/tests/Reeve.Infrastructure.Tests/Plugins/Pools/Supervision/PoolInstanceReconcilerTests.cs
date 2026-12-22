using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans;
using Reeve.Application.Bootstrap;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;
using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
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
    private readonly FakeSink sink = new();
    private readonly FakeLossAlerts lossAlerts = new();
    private readonly IPoolBindingReaper reaper = Substitute.For<IPoolBindingReaper>();
    private readonly IPoolOperations operations = Substitute.For<IPoolOperations>();
    private readonly IPoolHomes homes = Substitute.For<IPoolHomes>();
    private readonly FakeRegistrations registrations = new();
    private readonly FakeRoster roster = new(PoolId);
    private readonly CollectedLog log = new();
    private readonly PoolBackoffResets resets = new();
    private readonly PoolEnsureSignal signal = new();
    private readonly IReplicaPhase phase = Substitute.For<IReplicaPhase>();
    private readonly ISafeModeState safeMode = Substitute.For<ISafeModeState>();
    private readonly IClusterGenerations generations = Substitute.For<IClusterGenerations>();
    private readonly FakeBuilds builds = new();
    private readonly PluginRegistry registry = new(new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));
    private readonly PooledProxies proxies;

    public PoolInstanceReconcilerTests()
    {
        proxies = new PooledProxies(registry, () => throw new InvalidOperationException(), generations, TimeProvider.System);
        phase.Current.Returns(ReplicaPhase.Serving);
        safeMode.IsActive.Returns(false);
        builds.Loaded[Type] = new PooledTypeLoad.Loaded("1.0.0");
        Reaped();
        operations.OperateAsync(Arg.Any<Guid>(), Arg.Any<PoolOperationKind>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<PoolOperation>(new PoolOperation.Accepted()));
        Generation(41, installed: "1.0.0");
    }

    private PoolInstanceReconciler Reconciler() =>
        new(roster, supervisors, registrations, builds, generations, proxies, sink, lossAlerts, signal, resets, reaper, homes, operations, phase, safeMode, clock, log);

    private void Reaped(params ReapedInstance[] instances) =>
        reaper.PassAsync(Arg.Any<IReadOnlySet<string>>(), Arg.Any<IReadOnlySet<string>>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ReapedInstance>>(instances));

    private ReapedInstance Reap(long? incarnation = null) => new(PoolId, instance, incarnation);

    [Fact]
    public async Task The_instances_whose_bindings_were_released_while_the_pool_was_away_are_reloaded_when_it_returns()
    {
        Reaped(Reap());
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        await operations.Received(1).OperateAsync(instance, PoolOperationKind.Reload, Arg.Any<CancellationToken>());
        reaper.DidNotReceiveWithAnyArgs().PutBack(default!);
    }

    [Fact]
    public async Task An_instance_an_ensure_or_a_settle_read_shows_running_on_a_binding_this_replica_lost_is_reloaded_without_waiting_for_its_pool_to_return()
    {
        reaper.Orphaned(PoolId, HomeRoster.Unknown, Arg.Is<PoolObserved>(observed => observed == supervisors.Observed)).Returns([Reap(7)]);
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();
        await operations.Received(1).OperateAsync(instance, PoolOperationKind.Reload, Arg.Any<CancellationToken>());
        proxies.Apply(PoolId, new PoolObserved(41, "build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.Fixed));
        await reconciler.SettleAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        await operations.Received(2).OperateAsync(instance, PoolOperationKind.Reload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_instance_homed_on_a_replica_that_left_the_registry_is_reloaded_when_the_roster_the_pool_registry_answers_hands_it_out()
    {
        var roster = new HomeRoster(["replica-a", "replica-c"]);
        reaper.NeedsRoster(Arg.Any<PoolObserved>()).Returns(true);
        homes.RosterAsync(Arg.Is<ConnectedPool>(pool => pool.PoolId == PoolId), Arg.Any<CancellationToken>()).Returns(Task.FromResult(roster));
        reaper.Orphaned(PoolId, roster, Arg.Any<PoolObserved>()).Returns([Reap(7)]);
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        await operations.Received(1).OperateAsync(instance, PoolOperationKind.Reload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_registry_is_not_asked_for_the_roster_when_no_running_instance_is_homed_on_another_replica()
    {
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);

        await homes.DidNotReceiveWithAnyArgs().RosterAsync(default!, default);
    }

    [Fact]
    public async Task A_settle_read_observes_only_the_pools_that_list_an_instance_starting_or_stopping_and_sends_no_desired_set()
    {
        roster.Add("pool-b");
        proxies.Apply(PoolId, new PoolObserved(41, "build", [new ObservedInstance(instance, 0, new InstanceState.Starting())], ObservationStamps.Fixed));
        proxies.Apply("pool-b", new PoolObserved(41, "build", [new ObservedInstance(Guid.NewGuid(), 0, new InstanceState.Stopped())], ObservationStamps.Fixed));
        supervisors.Observed = new PoolObserved(41, "build", [new ObservedInstance(instance, 0, new InstanceState.Failed(new Fault("instance_start_failed", "The start failed.", new Dictionary<string, string>())))], ObservationStamps.Fixed);
        var reconciler = Reconciler();

        await reconciler.SettleAsync(CancellationToken.None);
        await reconciler.SettleAsync(CancellationToken.None);

        supervisors.Observed_.Should().Equal(PoolId);
        supervisors.Ensured.Should().BeEmpty();
        sink.Applied.Should().ContainSingle().Which.Should().BeSameAs(supervisors.Observed);
        proxies.Settling(ConnectedPools.Of(PoolId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pass_hands_the_applier_the_pools_this_replica_knows_so_that_it_forgets_the_order_of_the_others()
    {
        await Reconciler().PassAsync(CancellationToken.None);

        sink.Retained.Should().ContainSingle().Which.Should().BeEquivalentTo([PoolId, "pool-unreachable"]);
    }

    [Fact]
    public async Task A_pass_that_reaps_nothing_reloads_nothing()
    {
        await Reconciler().PassAsync(CancellationToken.None);

        await operations.DidNotReceiveWithAnyArgs().OperateAsync(default, default, default);
    }

    [Fact]
    public async Task A_reload_the_pool_does_not_accept_is_logged_and_does_not_fail_the_pass()
    {
        Reaped(Reap());
        operations.OperateAsync(Arg.Any<Guid>(), Arg.Any<PoolOperationKind>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<PoolOperation>(new PoolOperation.Refused("instance_not_running", "Not running.")));
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        supervisors.Ensured.Should().ContainSingle();
        reaper.DidNotReceiveWithAnyArgs().PutBack(default!);
        log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    [Theory]
    [InlineData("unconfirmed")]
    [InlineData("unreachable")]
    [InlineData("throws")]
    public async Task A_reload_that_is_not_settled_puts_the_instance_back_and_is_logged_at_warning(string answer)
    {
        var reaped = Reap();
        Reaped(reaped);
        operations.OperateAsync(Arg.Any<Guid>(), Arg.Any<PoolOperationKind>(), Arg.Any<CancellationToken>()).Returns(_ => answer switch
        {
            "unconfirmed" => Task.FromResult<PoolOperation>(new PoolOperation.Unconfirmed("late")),
            "unreachable" => Task.FromResult<PoolOperation>(new PoolOperation.Unreachable("away")),
            _ => Task.FromException<PoolOperation>(new InvalidOperationException("broke")),
        });
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        reaper.Received(1).PutBack(reaped);
        log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Theory]
    [InlineData("notplaced")]
    [InlineData("refused")]
    [InlineData("notrunning")]
    public async Task A_reload_the_pool_answers_finally_is_not_put_back(string answer)
    {
        Reaped(Reap());
        operations.OperateAsync(Arg.Any<Guid>(), Arg.Any<PoolOperationKind>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<PoolOperation>(answer switch
        {
            "notplaced" => new PoolOperation.NotPlaced("no pool"),
            "refused" => new PoolOperation.Refused("instance_start_failed", "broke"),
            _ => new PoolOperation.Refused("instance_not_running", "not running"),
        }));
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        reaper.DidNotReceiveWithAnyArgs().PutBack(default!);
    }

    [Fact]
    public async Task A_stale_refusal_is_put_back_and_so_is_an_instance_whose_row_is_gone_or_whose_type_left_the_pool_not()
    {
        var reaped = Reap();
        Reaped(reaped);
        operations.OperateAsync(Arg.Any<Guid>(), Arg.Any<PoolOperationKind>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PoolOperation>(new PoolOperation.Refused(PoolOperations.Stale, "changed")));
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();
        reaper.Received(1).PutBack(reaped);

        reaper.ClearReceivedCalls();
        operations.ClearReceivedCalls();
        Generation(42, installed: "1.0.0", assigned: false);
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        await operations.DidNotReceiveWithAnyArgs().OperateAsync(default, default, default);
        reaper.DidNotReceiveWithAnyArgs().PutBack(default!);
    }

    [Fact]
    public async Task An_instance_that_runs_in_another_incarnation_than_at_the_reap_is_not_reloaded_and_not_put_back()
    {
        supervisors.Observed = new PoolObserved(41, "build", [new ObservedInstance(instance, 9, RunningState(9))], ObservationStamps.Fixed);
        Reaped(Reap(incarnation: 4));
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.WhenReloadedAsync();

        await operations.DidNotReceiveWithAnyArgs().OperateAsync(default, default, default);
        reaper.DidNotReceiveWithAnyArgs().PutBack(default!);
    }

    [Fact]
    public async Task A_reload_that_is_still_waiting_does_not_hold_up_the_pass_or_the_ensure_of_the_pool()
    {
        var release = new TaskCompletionSource<PoolOperation>(TaskCreationOptions.RunContinuationsAsynchronously);
        operations.OperateAsync(Arg.Any<Guid>(), Arg.Any<PoolOperationKind>(), Arg.Any<CancellationToken>()).Returns(release.Task);
        Reaped(Reap());
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().ContainSingle();
        reconciler.WhenReloadedAsync().IsCompleted.Should().BeFalse();
        release.SetResult(new PoolOperation.Accepted());
        await reconciler.WhenReloadedAsync().WaitAsync(Guard);
    }

    private static InstanceState.Running RunningState(long incarnation) => new(
        [],
        new InstanceBuild(Type, "sha", "digest", 1),
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Reeve.PluginHost.Protocol.Plugins.InstanceFacts(null, null, null, null, null, "1.0.0"), Reeve.PluginHost.Protocol.Plugins.PoolPluginJson.Default.InstanceFacts),
        new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch),
        incarnation);

    private static InstanceState Running() => new InstanceState.Running(
        [], new InstanceBuild(Type, "sha", "digest", 1), ReadOnlyMemory<byte>.Empty, new InstanceHealth(InstanceHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), 1);

    private static InstanceState Failed(string code) => new InstanceState.Failed(new Fault(code, "failed", new Dictionary<string, string>()));

    private PoolObserved OldPoolShows(InstanceState? state, long sequence)
    {
        var observed = new PoolObserved(41, "build", state is null ? [] : [new ObservedInstance(instance, 0, state)], ObservationStamps.At(sequence));
        supervisors.ObservedBy[PoolId] = observed;
        proxies.Apply(PoolId, observed);
        return observed;
    }

    private IEnumerable<Guid> StartedInTheNewPool() => supervisors.Ensured.SelectMany(set => set.Instances).Select(started => started.InstanceId);

    public static TheoryData<string> CopiesThatMayStillLive => new("starting", "running", "stopping", InstanceFaults.StopFailed, InstanceFaults.LifecycleTimeout, InstanceFaults.LifecycleUnconfirmed);

    public static TheoryData<string> CopiesThatAreGone => new("stopped", "gone", "start-failed");

    private static InstanceState? StateNamed(string name) => name switch
    {
        "starting" => new InstanceState.Starting(),
        "running" => Running(),
        "stopping" => new InstanceState.Stopping(),
        "stopped" => new InstanceState.Stopped(),
        "gone" => null,
        _ => Failed(name == "start-failed" ? InstanceFaults.NotStartable : name),
    };

    [Theory]
    [MemberData(nameof(CopiesThatMayStillLive))]
    public async Task A_type_moved_to_another_pool_starts_nothing_there_while_the_pool_it_left_may_still_hold_a_copy(string copy)
    {
        roster.Add("pool-b");
        Generation(41, installed: "1.0.0", pool: "pool-b");
        OldPoolShows(StateNamed(copy), 1);

        await Reconciler().PassAsync(CancellationToken.None);

        StartedInTheNewPool().Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(CopiesThatAreGone))]
    public async Task A_type_moved_to_another_pool_starts_there_once_the_pool_it_left_reports_the_copy_gone(string copy)
    {
        roster.Add("pool-b");
        Generation(41, installed: "1.0.0", pool: "pool-b");
        OldPoolShows(StateNamed("running"), 1);
        var reconciler = Reconciler();
        await reconciler.PassAsync(CancellationToken.None);
        StartedInTheNewPool().Should().BeEmpty();

        OldPoolShows(StateNamed(copy), 2);
        await reconciler.PassAsync(CancellationToken.None);

        StartedInTheNewPool().Should().Equal(instance);
    }

    [Fact]
    public async Task A_type_moved_out_of_a_pool_that_is_lost_everywhere_starts_in_the_new_pool_at_once()
    {
        roster.Add("pool-b");
        Generation(41, installed: "1.0.0", pool: "pool-b");
        OldPoolShows(StateNamed("running"), 1);
        lossAlerts.Open = new HashSet<string> { PoolId };

        await Reconciler().PassAsync(CancellationToken.None);

        StartedInTheNewPool().Should().Equal(instance);
    }

    [Fact]
    public async Task A_settle_read_that_shows_the_old_pool_free_of_the_copy_asks_for_a_pass_so_that_the_new_pool_starts_it()
    {
        roster.Add("pool-b");
        Generation(41, installed: "1.0.0", pool: "pool-b");
        OldPoolShows(StateNamed("stopping"), 1);
        var reconciler = Reconciler();
        await reconciler.PassAsync(CancellationToken.None);
        using var waiting = new CancellationTokenSource(Guard);
        var asked = signal.WaitAsync(waiting.Token);
        await reconciler.SettleAsync(CancellationToken.None);
        asked.IsCompleted.Should().BeFalse("the old pool still reports the copy stopping");

        OldPoolShows(StateNamed("stopped"), 2);
        await reconciler.SettleAsync(CancellationToken.None);

        await asked;
    }

    private void Generation(long head, string? installed, bool assigned = true, string? pool = null, long configurationVersion = 2)
    {
        var generation = Substitute.For<IGeneration>();
        generation.Head.Returns(head);
        generation.Get<PluginInstanceState>(PluginInstanceConvergence.AggregateType).Returns(new PluginInstanceState(new Dictionary<Guid, PluginInstanceRowState> { [instance] = new(Type, true, configurationVersion) }.ToFrozenDictionary()));
        generation.Get<PluginPoolAssignmentState>(PluginPoolAssignmentState.AggregateType).Returns(new PluginPoolAssignmentState((assigned ? new Dictionary<string, string> { [Type] = pool ?? PoolId } : []).ToFrozenDictionary()));
        generation.Get<PluginTypeState>(PluginTypeCatchUp.AggregateType).Returns(new PluginTypeState(
            (installed is null ? [] : new Dictionary<string, PluginTypeEntry> { [Type] = new(Type, null, installed, null, null) }).ToFrozenDictionary()));
        generation.Get<PluginGrantState>(PluginGrantConvergence.AggregateType).Returns(new PluginGrantState(FrozenDictionary<string, PluginGrantTypeState>.Empty));
        generations.Current.Returns(generation);
    }

    [Fact]
    public async Task A_serving_replica_sends_the_pool_the_set_of_the_generation_it_read_after_its_observer_is_registered()
    {
        await Reconciler().PassAsync(CancellationToken.None);

        registrations.Waited.Should().Equal(PoolId);
        var desired = supervisors.Ensured.Should().ContainSingle().Which;
        desired.Generation.Should().Be(41);
        desired.Instances.Should().ContainSingle().Which.InstanceId.Should().Be(instance);
        sink.Applied.Should().ContainSingle();
    }

    [Theory]
    [InlineData(ReplicaPhase.Fenced, false)]
    [InlineData(ReplicaPhase.Serving, true)]
    public async Task A_replica_that_is_fenced_or_in_safe_mode_sends_nothing(ReplicaPhase replicaPhase, bool inSafeMode)
    {
        phase.Current.Returns(replicaPhase);
        safeMode.IsActive.Returns(inSafeMode);

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().BeEmpty();
        sink.Applied.Should().BeEmpty();
        sink.Lost.Should().BeEmpty();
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
    public async Task An_alert_that_cannot_be_read_hands_nothing_over_and_the_pass_still_ensures_the_pool()
    {
        lossAlerts.Unreadable = true;

        await Reconciler().PassAsync(CancellationToken.None);

        sink.Lost.Should().BeEmpty();
        supervisors.Ensured.Should().ContainSingle();
        log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task A_replica_before_its_first_generation_sends_nothing()
    {
        generations.Current.Returns((IGeneration?)null);

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().BeEmpty();
    }

    [Fact]
    public async Task A_desired_set_the_replica_sends_again_unchanged_is_logged_once_and_a_changed_set_is_logged_again()
    {
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);
        SendsLogged().Should().Be(1);

        Generation(42, installed: "1.0.0");
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);
        SendsLogged().Should().Be(2);

        Generation(42, installed: "1.0.0", configurationVersion: 3);
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);
        SendsLogged().Should().Be(3);
        supervisors.Ensured.Should().HaveCount(7);
    }

    [Fact]
    public async Task A_set_sent_again_after_the_replica_stayed_silent_for_the_pool_is_logged_again()
    {
        var reconciler = Reconciler();
        await reconciler.PassAsync(CancellationToken.None);
        Generation(42, installed: "2.0.0");
        await reconciler.PassAsync(CancellationToken.None);
        Generation(41, installed: "1.0.0");

        await reconciler.PassAsync(CancellationToken.None);

        SendsLogged().Should().Be(2);
    }

    [Fact]
    public async Task What_the_replica_remembers_of_a_pool_that_left_the_roster_is_dropped_so_that_a_pool_created_again_under_its_id_is_logged_again()
    {
        var reconciler = Reconciler();
        await reconciler.PassAsync(CancellationToken.None);
        SendsLogged().Should().Be(1);

        roster.Departed = true;
        await reconciler.PassAsync(CancellationToken.None);
        roster.Departed = false;
        await reconciler.PassAsync(CancellationToken.None);

        SendsLogged().Should().Be(2);
    }

    private int SendsLogged() =>
        log.Entries.Count(entry => entry.Level == LogLevel.Information && entry.Message.StartsWith("This replica sends the pool", StringComparison.Ordinal) && entry.Message.Contains("desired set of generation", StringComparison.Ordinal));

    [Fact]
    public async Task A_replica_whose_loaded_build_is_not_the_one_the_log_names_stays_silent_and_says_so_once()
    {
        Generation(42, installed: "2.0.0");
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().BeEmpty();
        log.Entries.Where(entry => entry.Level == LogLevel.Information && !entry.Message.StartsWith("This replica sends the pool", StringComparison.Ordinal)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_pool_the_replica_stays_silent_for_is_still_observed_so_that_proxies_and_health_stay_current()
    {
        Generation(42, installed: "2.0.0");
        supervisors.Observed = new PoolObserved(41, "b", [new ObservedInstance(instance, 0, new InstanceState.Stopped())], ObservationStamps.Fixed);

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().BeEmpty();
        supervisors.Observed_.Should().Equal(PoolId);
        sink.Applied.Should().ContainSingle().Which.Should().BeSameAs(supervisors.Observed);
    }

    [Fact]
    public async Task A_replica_that_loads_the_named_build_later_sends_the_set_and_the_pool_is_no_longer_silent()
    {
        Generation(42, installed: "2.0.0");
        var reconciler = Reconciler();
        await reconciler.PassAsync(CancellationToken.None);

        builds.Loaded[Type] = new PooledTypeLoad.Loaded("2.0.0");
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().ContainSingle().Which.Generation.Should().Be(42);
    }

    [Fact]
    public async Task An_ensure_that_does_not_answer_ends_at_its_deadline_and_the_next_pass_asks_again()
    {
        supervisors.Hang = true;
        var reconciler = Reconciler();

        var pass = reconciler.PassAsync(CancellationToken.None);
        clock.Advance(PoolInstanceReconciler.EnsureDeadline);
        await pass.WaitAsync(Guard);
        supervisors.Hang = false;
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().HaveCount(2);
        sink.Applied.Should().ContainSingle();
        log.Entries.Where(entry => entry.Level >= LogLevel.Warning).Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task The_loop_ensures_every_thirty_seconds_and_again_when_a_change_is_signalled()
    {
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await supervisors.WaitForAsync(1).WaitAsync(Guard);

            clock.Advance(SupervisorTimings.EnsureInterval);
            await supervisors.WaitForAsync(2).WaitAsync(Guard);
            signal.Notify();
            await supervisors.WaitForAsync(3).WaitAsync(Guard);

            supervisors.Ensured.Should().HaveCount(3);
            roster.Waiters.Should().Be(1, "one waiter for the next connection lasts across the turns of the loop");
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_pool_that_connects_again_is_ensured_at_once_without_waiting_for_the_thirty_second_tick()
    {
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await supervisors.WaitForAsync(1).WaitAsync(Guard);

            roster.Connect();
            await supervisors.WaitForAsync(2).WaitAsync(Guard);

            supervisors.Ensured.Should().HaveCount(2);
            roster.Waiters.Should().Be(2, "the loop waits for the connection after the one it took");
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_committed_instance_change_leads_to_an_ensure_before_the_thirty_second_tick_and_again_when_its_convergence_ends_even_in_failure()
    {
        var convergence = Substitute.For<IPluginInstanceConvergence>();
        var gate = new TaskCompletionSource();
        convergence.RunAsync(Arg.Any<IGeneration>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(gate.Task);
        var services = new ServiceCollection()
            .AddSingleton(convergence)
            .AddSingleton<IPooledInstances>(new PooledInstances(generations, registry, proxies, signal, resets, Substitute.For<IPoolOperations>(), () => Reeve.Tests.Shared.NoPoolClients.Instance, clock))
            .BuildServiceProvider();
        var state = new PluginInstanceState(new Dictionary<Guid, PluginInstanceRowState> { [instance] = new(Type, true, 2) }.ToFrozenDictionary());
        var result = new PluginInstanceStateReconciler(null!, services).ResultOf(state, 1, true);
        var reconciler = Reconciler();
        await reconciler.StartAsync(CancellationToken.None);
        try
        {
            await supervisors.WaitForAsync(1).WaitAsync(Guard);

            var deferred = result.Deferred!(generations.Current!, CancellationToken.None);
            await supervisors.WaitForAsync(2).WaitAsync(Guard);
            gate.SetException(new InvalidOperationException("The convergence failed."));
            await Assert.ThrowsAsync<InvalidOperationException>(() => deferred);
            await supervisors.WaitForAsync(3).WaitAsync(Guard);
        }
        finally
        {
            await reconciler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task After_the_grants_converged_only_the_failed_instances_are_started_again_by_the_operator_path()
    {
        var failed = Guid.NewGuid();
        supervisors.Observed = new PoolObserved(41, "b", [
            new ObservedInstance(instance, 0, new InstanceState.Stopped()),
            new ObservedInstance(failed, 0, new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())))], ObservationStamps.Fixed);
        resets.Request();

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Operated.Should().ContainSingle().Which.Should().Be((failed, "Start", 41L));
    }

    [Fact]
    public async Task A_stale_answer_to_the_restart_is_retried_once_with_the_head_this_replica_reads_now_and_never_the_held_generation()
    {
        var failed = Guid.NewGuid();
        supervisors.Observed = new PoolObserved(41, "b", [new ObservedInstance(failed, 0, new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())))], ObservationStamps.Fixed);
        supervisors.StaleAt = 50;
        supervisors.WhenStale = () => Generation(55, installed: "1.0.0");
        resets.Request();

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Operated.Should().Equal((failed, "Start", 41L), (failed, "Start", 55L));
    }

    [Fact]
    public async Task A_reset_that_met_a_failed_ensure_stays_requested_until_a_pass_settles_it_and_is_then_spent()
    {
        var failed = Guid.NewGuid();
        supervisors.Observed = new PoolObserved(41, "b", [new ObservedInstance(failed, 0, new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())))], ObservationStamps.Fixed);
        supervisors.FailEnsure = true;
        resets.Request();
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        supervisors.FailEnsure = false;
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Operated.Should().ContainSingle();
    }

    private static ObservedInstance FailedInstance(Guid id) =>
        new(id, 0, new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())));

    [Fact]
    public async Task A_pool_whose_ensure_keeps_failing_does_not_make_the_healthy_pools_start_their_failed_instances_on_every_pass()
    {
        roster.Add("pool-b");
        supervisors.FailingPools.Add(PoolId);
        supervisors.Observed = new PoolObserved(41, "b", [FailedInstance(Guid.NewGuid())], ObservationStamps.Fixed);
        resets.Request();
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Operated.Should().ContainSingle("only the healthy pool spent its reset, once");
        supervisors.FailingPools.Clear();
        await reconciler.PassAsync(CancellationToken.None);
        supervisors.Operated.Should().HaveCount(2, "the pool that failed spends its own reset when its ensure settles");
    }

    [Fact]
    public async Task A_silent_pool_keeps_its_reset_until_it_sends()
    {
        Generation(42, installed: "2.0.0");
        supervisors.Observed = new PoolObserved(42, "b", [FailedInstance(Guid.NewGuid())], ObservationStamps.Fixed);
        resets.Request();
        var reconciler = Reconciler();

        await reconciler.PassAsync(CancellationToken.None);
        supervisors.Operated.Should().BeEmpty();
        builds.Loaded[Type] = new PooledTypeLoad.Loaded("2.0.0");
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Operated.Should().ContainSingle();
    }

    [Fact]
    public async Task A_restart_that_times_out_is_not_spent_and_is_tried_once_in_the_next_pass()
    {
        supervisors.Observed = new PoolObserved(41, "b", [FailedInstance(Guid.NewGuid())], ObservationStamps.Fixed);
        supervisors.HangOperate = true;
        resets.Request();
        var reconciler = Reconciler();

        var first = reconciler.PassAsync(CancellationToken.None);
        await supervisors.OperateStarted.Task.WaitAsync(Guard);
        clock.Advance(PoolInstanceReconciler.OperateDeadline);
        await first.WaitAsync(Guard);
        supervisors.HangOperate = false;
        await reconciler.PassAsync(CancellationToken.None);
        await reconciler.PassAsync(CancellationToken.None);

        supervisors.Operated.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_type_refused_here_is_reported_to_the_applier_while_the_pool_is_still_ensured()
    {
        builds.Loaded[Type] = new PooledTypeLoad.Refused("The manifest is missing.");

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Ensured.Should().ContainSingle().Which.Instances.Should().BeEmpty();
        sink.Refused.Should().ContainSingle().Which.Should().ContainSingle().Which.Text.Should().Be("The manifest is missing.");
    }

    [Fact]
    public async Task Without_a_reset_no_instance_is_started_by_the_operator_path()
    {
        supervisors.Observed = new PoolObserved(41, "b", [new ObservedInstance(Guid.NewGuid(), 0, new InstanceState.Failed(new Fault("x", "broke", new Dictionary<string, string>())))], ObservationStamps.Fixed);

        await Reconciler().PassAsync(CancellationToken.None);

        supervisors.Operated.Should().BeEmpty();
    }

    private sealed class FakeSupervisors : IPoolSupervisors
    {
        private readonly Lock gate = new();
        private readonly List<DesiredInstances> ensured = [];
        private readonly List<(Guid, string, long)> operated = [];
        private readonly List<(int Count, TaskCompletionSource Signal)> waiting = [];

        public bool Hang { get; set; }

        public PoolObserved Observed { get; set; } = new(41, "build", [], ObservationStamps.Fixed);

        public Dictionary<string, PoolObserved> ObservedBy { get; } = [];

        public long? StaleAt { get; set; }

        public Action? WhenStale { get; set; }

        public bool FailEnsure { get; set; }

        public HashSet<string> FailingPools { get; } = [];

        public bool HangOperate { get; set; }

        public TaskCompletionSource OperateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<DesiredInstances> Ensured
        {
            get
            {
                lock (gate)
                {
                    return [.. ensured];
                }
            }
        }

        public IReadOnlyList<(Guid, string, long)> Operated
        {
            get
            {
                lock (gate)
                {
                    return [.. operated];
                }
            }
        }

        public Task WaitForAsync(int count)
        {
            lock (gate)
            {
                if (ensured.Count >= count)
                {
                    return Task.CompletedTask;
                }

                var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiting.Add((count, signal));
                return signal.Task;
            }
        }

        public async Task<PoolObserved> EnsureAsync(ConnectedPool pool, DesiredInstances desired, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                ensured.Add(desired);
                foreach (var entry in waiting.Where(entry => ensured.Count >= entry.Count).ToList())
                {
                    waiting.Remove(entry);
                    entry.Signal.TrySetResult();
                }
            }

            if (FailEnsure || FailingPools.Contains(pool.PoolId))
            {
                throw new InvalidOperationException("The supervisor could not be reached.");
            }

            if (Hang)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return ObservedBy.GetValueOrDefault(pool.PoolId) ?? Observed;
        }

        public List<string> Observed_ { get; } = [];

        public Task<SpreadAnswer> SpreadAsync(ConnectedPool pool, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PoolObserved> ObserveAsync(ConnectedPool pool, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Observed_.Add(pool.PoolId);
            }

            return Task.FromResult(ObservedBy.GetValueOrDefault(pool.PoolId) ?? Observed);
        }

        public async Task<OperatorAnswer> OperateAsync(ConnectedPool pool, Guid instanceId, InstanceOperation operation, long generation, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                operated.Add((instanceId, operation.GetType().Name, generation));
            }

            OperateStarted.TrySetResult();
            if (HangOperate)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (StaleAt is { } held && generation < held)
            {
                WhenStale?.Invoke();
                return new OperatorAnswer.Stale(held);
            }

            return new OperatorAnswer.Accepted();
        }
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

        public IReadOnlyList<ConnectedPool> Connected() => [.. pools];

        public bool Departed { get; set; }

        public IReadOnlySet<string> Known() => Departed ? new HashSet<string>(["pool-unreachable"]) : new HashSet<string>([.. poolIds, "pool-unreachable"]);

        private TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Waiters { get; private set; }

        public void Connect() => Interlocked.Exchange(ref next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        public Task NextConnectionAsync(CancellationToken cancellationToken)
        {
            Waiters++;
            return Volatile.Read(ref next).Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class FakeBuilds : IPooledTypeBuilds
    {
        public Dictionary<string, PooledTypeLoad> Loaded { get; } = new(StringComparer.OrdinalIgnoreCase);

        PooledTypeLoad IPooledTypeBuilds.LoadOf(string pluginTypeId, string? installedVersion) => Loaded.GetValueOrDefault(pluginTypeId) ?? new PooledTypeLoad.Behind();

        public Task<PooledTypeBuild> BuildAsync(string pluginTypeId, CancellationToken cancellationToken) =>
            Task.FromResult(new PooledTypeBuild("sha", "digest", "Plugin.dll"));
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
