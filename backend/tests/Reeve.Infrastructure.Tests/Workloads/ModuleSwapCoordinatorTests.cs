using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class ModuleSwapCoordinatorTests
{
    private const string Plugin = "zwave";
    private const string Target = "2.6.0";
    private const string LeaderReplica = "leader-1";
    private static readonly DateTimeOffset T0 = new(2026, 7, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeClusterBus _bus = new();
    private readonly IModuleSwapReporter _reporter = Substitute.For<IModuleSwapReporter>();
    private readonly IWorkloadUpdateWalkTrigger _walk = Substitute.For<IWorkloadUpdateWalkTrigger>();
    private readonly MutableClock _clock = new(T0);
    private readonly IServiceScopeFactory _scopes = Substitute.For<IServiceScopeFactory>();
    private readonly Guid _leaderIncarnation = Guid.NewGuid();
    private readonly Dictionary<string, Guid> _incarnations;
    private Func<ModuleSwapAck, CancellationToken, Task>? _fold;

    public ModuleSwapCoordinatorTests() => _incarnations = new() { [LeaderReplica] = _leaderIncarnation };

    private readonly CountedTime _time = new(T0);

    private ModuleSwapCoordinator NewCoordinator(
        IPluginRollCensus? census = null, IOwnershipCoordinationMode? coordinationMode = null)
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns(LeaderReplica);
        _reporter.When(r => r.FoldPublishesInto(Arg.Any<Func<ModuleSwapAck, CancellationToken, Task>>()))
            .Do(call => _fold = call.Arg<Func<ModuleSwapAck, CancellationToken, Task>>());
        return new ModuleSwapCoordinator(
            _bus, identity, _reporter, _walk, _clock,
            _scopes, NullLogger<ModuleSwapCoordinator>.Instance,
            census ?? Substitute.For<IPluginRollCensus>(), coordinationMode ?? Substitute.For<IOwnershipCoordinationMode>(),
            Options.Create(new PluginRollOptions()), _time);
    }

    private Guid IncarnationOf(string replicaId)
    {
        if (!_incarnations.TryGetValue(replicaId, out var incarnation))
        {
            incarnation = Guid.NewGuid();
            _incarnations[replicaId] = incarnation;
        }

        return incarnation;
    }

    private ModuleSwapAck Report(
        string replicaId, string version, long sequence, Guid? incarnation = null, DateTimeOffset? at = null,
        string state = "loadedAt", string safeMode = "off", string plugin = Plugin) =>
        new(replicaId, plugin, version, at ?? _clock.UtcNow)
        {
            State = state,
            SafeMode = safeMode,
            Occurrences = [],
            Incarnation = incarnation ?? IncarnationOf(replicaId),
            Sequence = sequence,
        };

    private Task DeliverAsync(ModuleSwapAck ack) => _bus.DeliverAsync(ClusterChannels.ModuleSwapAck, ack);

    private Task ReportAsync(string replicaId, string version, long sequence = 1) => DeliverAsync(Report(replicaId, version, sequence));

    [Fact]
    public async Task A_report_is_kept_per_replica_type_and_incarnation()
    {
        var coord = NewCoordinator();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await DeliverAsync(Report("replica-A", "2.5.0", sequence: 7, incarnation: first));
        await DeliverAsync(Report("replica-A", Target, sequence: 1, incarnation: second));
        await DeliverAsync(Report("replica-A", "9.0.0", sequence: 8, incarnation: first, plugin: "hue"));
        await DeliverAsync(Report("replica-B", "1.0.0", sequence: 9, incarnation: first));

        coord.ReadReport("replica-A", Plugin, first)!.Version.Should().Be("2.5.0");
        coord.ReadReport("replica-A", Plugin, second)!.Version.Should().Be(Target);
        coord.ReadReport("replica-A", "hue", first)!.Version.Should().Be("9.0.0");
        coord.ReadReport("replica-B", Plugin, first)!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_lower_sequence_does_not_replace_a_higher_one()
    {
        var coord = NewCoordinator();
        var incarnation = IncarnationOf("replica-A");

        await DeliverAsync(Report("replica-A", Target, sequence: 5));
        await DeliverAsync(Report("replica-A", "2.5.0", sequence: 4));

        var report = coord.ReadReport("replica-A", Plugin, incarnation);
        report!.Version.Should().Be(Target);
        report.Sequence.Should().Be(5);
    }

    [Fact]
    public async Task A_higher_sequence_replaces_a_lower_one()
    {
        var coord = NewCoordinator();

        await DeliverAsync(Report("replica-A", "2.5.0", sequence: 4));
        await DeliverAsync(Report("replica-A", Target, sequence: 5));

        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A"))!.Version.Should().Be(Target);
    }

    [Fact]
    public async Task The_senders_clock_does_not_order_reports()
    {
        var coord = NewCoordinator();

        await DeliverAsync(Report("replica-A", Target, sequence: 5, at: T0));
        await DeliverAsync(Report("replica-A", "2.5.0", sequence: 4, at: T0.AddHours(1)));

        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A"))!.Version.Should().Be(Target);
    }

    [Fact]
    public async Task A_report_for_an_incarnation_the_census_does_not_name_is_not_read()
    {
        var coord = NewCoordinator();

        await DeliverAsync(Report("replica-A", Target, sequence: 1, incarnation: Guid.NewGuid()));

        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A")).Should().BeNull();
    }

    [Fact]
    public async Task An_ack_from_an_older_build_stores_no_report()
    {
        var coord = NewCoordinator();
        const string previousBuildJson =
            """{"replicaId":"replica-A","pluginTypeId":"zwave","loadedVersion":"2.6.0","atUtc":"2026-07-06T12:00:00+00:00","isAnnounceNudge":false}""";

        var ack = System.Text.Json.JsonSerializer.Deserialize<ModuleSwapAck>(
            previousBuildJson, Reeve.Infrastructure.Cluster.RedisClusterBus.JsonOptions);
        await _bus.DeliverAsync("workload_module_swap_ack", ack);

        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A")).Should().BeNull();
        _walk.DidNotReceive().Wake();
    }

    [Fact]
    public async Task The_reannounce_nudge_is_not_stored()
    {
        var coord = NewCoordinator();

        await DeliverAsync(new ModuleSwapAck("replica-A", ModuleSwapAck.AnnounceNudgePluginType, string.Empty, _clock.UtcNow)
        {
            State = "loadedAt", SafeMode = "off", Occurrences = [], Incarnation = IncarnationOf("replica-A"), Sequence = 1,
        });

        coord.ReadReport("replica-A", ModuleSwapAck.AnnounceNudgePluginType, IncarnationOf("replica-A")).Should().BeNull();
        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A")).Should().BeNull();
    }

    [Fact]
    public async Task This_replicas_own_publishes_reach_its_own_store()
    {
        var coord = NewCoordinator();
        _fold.Should().NotBeNull();

        await _fold!(Report(LeaderReplica, ModuleSwapAck.Sentinel, sequence: 1, state: "mixed"), CancellationToken.None);

        var report = coord.ReadReport(LeaderReplica, Plugin, _leaderIncarnation);
        report!.State.Should().Be(ReplicaTypeState.Mixed);
        report.Version.Should().BeNull("the sentinel names no version");
    }

    [Fact]
    public async Task An_accepted_report_wakes_the_walk()
    {
        NewCoordinator();

        await ReportAsync("replica-A", Target);
        _walk.Received(1).Wake();

        await _fold!(Report(LeaderReplica, Target, sequence: 1), CancellationToken.None);
        _walk.Received(2).Wake();
    }

    [Fact]
    public async Task An_ignored_ack_does_not_wake_it()
    {
        NewCoordinator();
        await ReportAsync("replica-A", Target, sequence: 5);
        _walk.ClearReceivedCalls();

        await DeliverAsync(new ModuleSwapAck("replica-A", Plugin, Target, _clock.UtcNow));
        await DeliverAsync(new ModuleSwapAck(LeaderReplica, ModuleSwapAck.AnnounceNudgePluginType, string.Empty, _clock.UtcNow));
        await ReportAsync("replica-A", Target, sequence: 5);
        await ReportAsync("replica-A", "2.5.0", sequence: 4);

        _walk.DidNotReceive().Wake();
    }

    [Fact]
    public async Task Asking_for_fresh_reports_publishes_the_nudge()
    {
        IModuleSwapCoordinator coord = NewCoordinator();

        await coord.RequestFleetReAnnounceAsync(CancellationToken.None);

        _bus.Published.Should().ContainSingle(p =>
            p.Channel == ClusterChannels.ModuleSwapAck && ((ModuleSwapAck)p.Payload!).IsAnnounceNudge);
    }

    [Fact]
    public async Task A_reconnect_nudges_the_fleet_and_re_announces_this_replica()
    {
        NewCoordinator();
        _reporter.ClearReceivedCalls();

        await _bus.TriggerReconcileAsync(ClusterChannels.ModuleSwapAck);

        _bus.Published.Should().Contain(p => ((ModuleSwapAck)p.Payload!).IsAnnounceNudge);
        await _reporter.Received(1).AnnounceAllLoadedAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_freshly_elected_leader_converges_through_the_reannounce()
    {
        var coord = NewCoordinator();
        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A")).Should().BeNull();

        await _bus.TriggerReconcileAsync(ClusterChannels.ModuleSwapAck);
        _bus.Published.Should().Contain(p =>
            p.Channel == ClusterChannels.ModuleSwapAck && ((ModuleSwapAck)p.Payload!).IsAnnounceNudge);

        await ReportAsync("replica-A", Target);
        await ReportAsync("replica-B", Target);

        coord.ReadReport("replica-A", Plugin, IncarnationOf("replica-A"))!.Version.Should().Be(Target);
        coord.ReadReport("replica-B", Plugin, IncarnationOf("replica-B"))!.Version.Should().Be(Target);
    }

    private static readonly TimeSpan Liveness = new PluginRollOptions().ReplicaLiveness;

    [Fact]
    public async Task A_replica_gone_from_the_census_loses_its_reports_but_a_live_peer_and_this_replica_keep_theirs()
    {
        var coord = NewCoordinator();
        var peerLives = new[] { Guid.NewGuid(), IncarnationOf("peer-live") };
        await DeliverAsync(Report("peer-live", "2.5.0", sequence: 1, incarnation: peerLives[0]));
        await DeliverAsync(Report("peer-live", Target, sequence: 1, incarnation: peerLives[1]));
        await ReportAsync(LeaderReplica, Target);
        for (var restart = 0; restart < 5; restart++)
        {
            await ReportAsync($"peer-gone-{restart}", Target);
        }

        coord.RetainReports(["peer-live"], Liveness);
        _time.Advance(Liveness * 2);
        coord.RetainReports(["peer-live"], Liveness);

        for (var restart = 0; restart < 5; restart++)
        {
            coord.ReadReport($"peer-gone-{restart}", Plugin, IncarnationOf($"peer-gone-{restart}")).Should().BeNull();
        }

        coord.ReadReport("peer-live", Plugin, peerLives[0])!.Version.Should().Be("2.5.0", "a live peer keeps its fault history");
        coord.ReadReport("peer-live", Plugin, peerLives[1])!.Version.Should().Be(Target);
        coord.ReadReport(LeaderReplica, Plugin, _leaderIncarnation).Should().NotBeNull("the local replica is never pruned");
    }

    [Fact]
    public async Task A_clustered_coordinator_with_no_roll_walking_forgets_a_departed_peer_on_its_own_timer()
    {
        var census = Substitute.For<IPluginRollCensus>();
        census.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<RollCensusMember>>(
                [new RollCensusMember(LeaderReplica, _leaderIncarnation), new RollCensusMember("peer-live", IncarnationOf("peer-live"))]));
        var mode = Substitute.For<IOwnershipCoordinationMode>();
        mode.IsClustered.Returns(true);
        using var coord = NewCoordinator(census, mode);
        await ReportAsync("peer-live", Target);
        await ReportAsync("peer-gone", Target);

        await TickAsync(census, 1, () => coord.ReadReport("peer-gone", Plugin, IncarnationOf("peer-gone")) is not null);
        coord.ReadReport("peer-gone", Plugin, IncarnationOf("peer-gone")).Should().NotBeNull("one absent tick is forgiven");
        await TickAsync(census, 2, () => coord.ReadReport("peer-gone", Plugin, IncarnationOf("peer-gone")) is not null);
        await TickAsync(census, 3, () => coord.ReadReport("peer-gone", Plugin, IncarnationOf("peer-gone")) is null);

        coord.ReadReport("peer-gone", Plugin, IncarnationOf("peer-gone")).Should().BeNull("two liveness windows of absence");
        coord.ReadReport("peer-live", Plugin, IncarnationOf("peer-live")).Should().NotBeNull();
    }

    [Fact]
    public async Task A_census_fault_on_a_tick_forgets_nothing()
    {
        var census = Substitute.For<IPluginRollCensus>();
        census.ReadAsync(Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RollCensusMember>>(_ => throw new InvalidOperationException("cluster members unreachable"));
        var mode = Substitute.For<IOwnershipCoordinationMode>();
        mode.IsClustered.Returns(true);
        using var coord = NewCoordinator(census, mode);
        await ReportAsync("peer", Target);

        for (var tick = 1; tick <= 4; tick++)
        {
            await TickAsync(census, tick, () => coord.ReadReport("peer", Plugin, IncarnationOf("peer")) is not null);
        }

        coord.ReadReport("peer", Plugin, IncarnationOf("peer")).Should().NotBeNull();
    }

    [Fact]
    public void An_unclustered_coordinator_reads_no_census_on_a_timer()
    {
        var census = Substitute.For<IPluginRollCensus>();
        var mode = Substitute.For<IOwnershipCoordinationMode>();
        mode.IsClustered.Returns(false);
        using var coord = NewCoordinator(census, mode);

        _time.Advance(Liveness * 5);

        _time.Timers.Should().Be(0, "no timer exists that could read the census");
        census.ReceivedCalls().Should().BeEmpty();
    }

    private async Task TickAsync(IPluginRollCensus census, int expectedReads, Func<bool> expectedState)
    {
        _time.Advance(Liveness);
        try { await Spin.UntilAsync(() => census.ReceivedCalls().Count() >= expectedReads && expectedState(), TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { }

        census.ReceivedCalls().Count().Should().Be(expectedReads);
        expectedState().Should().BeTrue();
    }

    private sealed class CountedTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _timers;

        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Interlocked.Increment(ref _timers);
            return timer;
        }
    }

    private sealed class MutableClock : ISystemClock, IWorkloadClock
    {
        private DateTimeOffset _now;
        public MutableClock(DateTimeOffset start) => _now = start;
        public DateTimeOffset UtcNow => _now;
    }
}
