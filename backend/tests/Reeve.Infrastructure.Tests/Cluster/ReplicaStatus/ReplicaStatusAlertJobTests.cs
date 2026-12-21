using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReplicaStatusAlertJobTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider time = new(Start);

    private ReplicaStatusAlertJob Service(ReplicaStatusAlertReconciler reconciler,
        ReplicaBootStatePruner? pruner = null, IReplicaBootStateStore? stampStore = null,
        Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner? diagnosticsPruner = null, TimeProvider? clock = null) =>
        new(reconciler, StamperOver(stampStore ?? Substitute.For<IReplicaBootStateStore>()), pruner ?? PrunerOver(Substitute.For<IReplicaBootStateStore>()),
            diagnosticsPruner ?? Substitute.For<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner>(),
            Options.Create(new CoordinationOptions()), clock ?? time, NullLogger<ReplicaStatusAlertJob>.Instance);

    private ReplicaLivenessStamper StamperOver(IReplicaBootStateStore bootState)
    {
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        return new ReplicaLivenessStamper(bootState, roster, clock, NullLogger<ReplicaLivenessStamper>.Instance);
    }

    private ReplicaBootStatePruner PrunerOver(IReplicaBootStateStore bootState)
    {
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        return new ReplicaBootStatePruner(bootState, roster, clock, NullLogger<ReplicaBootStatePruner>.Instance);
    }

    [Fact]
    public async Task Liveness_is_written_once_a_minute_by_the_owner_not_on_every_pass()
    {
        var stampStore = Substitute.For<IReplicaBootStateStore>();
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var reconciler = new ReplicaStatusAlertReconciler(roster, Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            Substitute.For<IOpenAlertReader>(), new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var service = Service(reconciler, stampStore: stampStore);
        await service.RunOnceAsync(CancellationToken.None);
        time.Advance(ReplicaStatusAlertJob.Interval);
        await service.RunOnceAsync(CancellationToken.None);
        await stampStore.ReceivedWithAnyArgs(1).MarkSeenLiveAsync(default!, default, default);

        time.Advance(ReplicaStatusAlertJob.Interval);
        await service.RunOnceAsync(CancellationToken.None);
        await stampStore.ReceivedWithAnyArgs(2).MarkSeenLiveAsync(default!, default, default);
    }

    [Fact]
    public async Task Liveness_keeps_being_stamped_after_the_wall_clock_steps_back()
    {
        var stampStore = Substitute.For<IReplicaBootStateStore>();
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var reconciler = new ReplicaStatusAlertReconciler(roster, Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            Substitute.For<IOpenAlertReader>(), new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var steppable = new SteppableWallClock(time);
        var service = Service(reconciler, stampStore: stampStore, clock: steppable);
        await service.RunOnceAsync(CancellationToken.None);

        steppable.Offset = -TimeSpan.FromDays(190);
        time.Advance(ReplicaStatusAlertJob.StampInterval);
        await service.RunOnceAsync(CancellationToken.None);

        await stampStore.ReceivedWithAnyArgs(2).MarkSeenLiveAsync(default!, default, default);
    }

    private sealed class SteppableWallClock(FakeTimeProvider inner) : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Offset;
        public override long GetTimestamp() => inner.GetTimestamp();
        public override long TimestampFrequency => inner.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    [Fact]
    public async Task The_job_passes_on_each_interval_until_stop_and_a_new_tenure_stamps_at_its_first_pass()
    {
        var stampStore = Substitute.For<IReplicaBootStateStore>();
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var reconciler = new ReplicaStatusAlertReconciler(roster, Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            Substitute.For<IOpenAlertReader>(), new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var job = Service(reconciler, stampStore: stampStore);

        for (var tenure = 1; tenure <= 2; tenure++)
        {
            using var stop = new CancellationTokenSource();
            var run = job.RunAsync(new Reeve.Tests.Shared.TestOwnedContext(ReplicaStatusAlertJob.Key), stop.Token);
            run.IsCompleted.Should().BeFalse();
            time.Advance(ReplicaStatusAlertJob.Interval);
            await Spin.UntilAsync(() => stampStore.ReceivedCalls().Count() >= tenure, TimeSpan.FromSeconds(30));

            await stampStore.ReceivedWithAnyArgs(tenure).MarkSeenLiveAsync(default!, default, default);
            await stop.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed record Tenures(ReplicaStatusAlertJob Job, IAlertRegistry Registry, FixedPoolAlertFacts Facts, IReplicaBootStateStore Stamps);

    private Tenures PoolJob(IReadOnlyList<OpenAlertRef> open)
    {
        var stampStore = Substitute.For<IReplicaBootStateStore>();
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(_ => Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), time.GetUtcNow(), TimeSpan.FromHours(24))));
        var registry = Substitute.For<IAlertRegistry>();
        registry.ClearAsync(default!, default, default, default).ReturnsForAnyArgs(true);
        var reader = Substitute.For<IOpenAlertReader>();
        reader.ListOpenAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(open));
        var facts = new FixedPoolAlertFacts();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        var reconciler = new ReplicaStatusAlertReconciler(roster, Substitute.For<IPluginInstanceNames>(), registry, reader, facts, clock, NullLogger<ReplicaStatusAlertReconciler>.Instance);
        return new Tenures(Service(reconciler, stampStore: stampStore), registry, facts, stampStore);
    }

    private async Task Tenure(Tenures rig, int number)
    {
        using var stop = new CancellationTokenSource();
        var run = rig.Job.RunAsync(new Reeve.Tests.Shared.TestOwnedContext(ReplicaStatusAlertJob.Key), stop.Token);
        time.Advance(ReplicaStatusAlertJob.Interval);
        await Spin.UntilAsync(() => rig.Stamps.ReceivedCalls().Count() >= number, TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static ConnectingPoolFact Pool(PoolSilos silos) => new("garage", 1, 3, silos);

    [Fact]
    public async Task A_new_tenure_judges_a_short_pool_afresh_and_does_not_raise_the_degraded_alert_from_the_last_tenure()
    {
        var rig = PoolJob([]);
        rig.Facts.Pools.Add(Pool(new PoolSilos.Counted(1)));
        await Tenure(rig, 1);
        time.Advance(TimeSpan.FromMinutes(10));

        await Tenure(rig, 2);

        var raised = rig.Registry.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IAlertRegistry.RaiseAsync));
        raised.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_tenure_does_not_clear_a_standing_degraded_alert_on_a_failed_first_read_after_a_full_last_tenure()
    {
        var rig = PoolJob([new OpenAlertRef("standing", "plugin.pool_degraded", new Dictionary<string, string> { ["poolId"] = "garage" }, null)]);
        rig.Facts.Pools.Add(Pool(new PoolSilos.Counted(3)));
        await Tenure(rig, 1);
        rig.Registry.ClearReceivedCalls();
        rig.Facts.Pools[0] = Pool(new PoolSilos.Unreadable());

        await Tenure(rig, 2);

        await rig.Registry.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default, default);
    }

    [Fact]
    public async Task Rows_of_replicas_that_left_are_pruned_by_the_owner_once_an_hour()
    {
        var old = new ReplicaBootStateRow("gone", 0, Start.AddDays(-99), null, null);
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>([old]));
        bootState.RemoveIfUnchangedAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(true));
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [old], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var reconciler = new ReplicaStatusAlertReconciler(roster,
            Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(), Substitute.For<IOpenAlertReader>(),
            new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var service = Service(reconciler, PrunerOver(bootState));
        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);
        await bootState.Received(1).RemoveIfUnchangedAsync(old, Arg.Any<CancellationToken>());

        time.Advance(ReplicaStatusAlertJob.PruneInterval + TimeSpan.FromSeconds(1));
        await service.RunOnceAsync(CancellationToken.None);
        await bootState.Received(2).RemoveIfUnchangedAsync(old, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_maintenance_pass_prunes_gateway_diagnostics_once_an_hour()
    {
        var known = Substitute.For<IReplicaRosterReader>();
        known.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var reconciler = new ReplicaStatusAlertReconciler(known,
            Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(), Substitute.For<IOpenAlertReader>(),
            new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var pruner = Substitute.For<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner>();
        var service = Service(reconciler, diagnosticsPruner: pruner);
        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);
        await pruner.Received(1).PruneAsync(Arg.Any<CancellationToken>());

        time.Advance(ReplicaStatusAlertJob.PruneInterval + TimeSpan.FromSeconds(1));
        await service.RunOnceAsync(CancellationToken.None);
        await pruner.Received(2).PruneAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reconciliation_that_throws_does_not_skip_the_gateway_diagnostics_prune()
    {
        var openAlerts = Substitute.For<IOpenAlertReader>();
        openAlerts.ListOpenAsync(default!, default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<OpenAlertRef>>(new InvalidOperationException("alerts down")));
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        var reconciler = new ReplicaStatusAlertReconciler(roster,
            Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            openAlerts, new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var pruner = Substitute.For<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner>();
        var service = Service(reconciler, diagnosticsPruner: pruner);
        await service.RunOnceAsync(CancellationToken.None);

        await pruner.Received(1).PruneAsync(Arg.Any<CancellationToken>());
    }

    private static ReplicaStatusAlertReconciler IdleReconciler()
    {
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("reeve-0", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Start, TimeSpan.FromHours(24))));
        return new ReplicaStatusAlertReconciler(roster, Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            Substitute.For<IOpenAlertReader>(), new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
    }

    [Fact]
    public async Task A_timeout_in_the_boot_state_prune_is_a_failed_step_and_the_gateway_diagnostics_prune_still_runs()
    {
        var bootState = Substitute.For<IReplicaBootStateStore>();
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromException<IReadOnlyList<ReplicaBootStateRow>>(new TaskCanceledException("timed out")));
        var pruner = Substitute.For<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner>();
        var service = Service(IdleReconciler(), PrunerOver(bootState), diagnosticsPruner: pruner);

        var pass = () => service.RunOnceAsync(CancellationToken.None);

        await pass.Should().NotThrowAsync();
        await pruner.Received(1).PruneAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_timeout_in_one_step_does_not_skip_the_steps_after_it()
    {
        var stampStore = Substitute.For<IReplicaBootStateStore>();
        var pruner = Substitute.For<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner>();
        pruner.PruneAsync(default).ReturnsForAnyArgs(Task.FromException<int>(new TaskCanceledException("timed out")));
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ReplicaRoster>(new TaskCanceledException("timed out")));
        var reconciler = new ReplicaStatusAlertReconciler(roster, Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            Substitute.For<IOpenAlertReader>(), new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var service = Service(reconciler, stampStore: stampStore, diagnosticsPruner: pruner);

        var pass = () => service.RunOnceAsync(CancellationToken.None);

        await pass.Should().NotThrowAsync("a step's timeout is that step failing");
        await stampStore.ReceivedWithAnyArgs(1).MarkSeenLiveAsync(default!, default, default);
        await pruner.Received(1).PruneAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_in_a_step_still_ends_the_pass()
    {
        var pruner = Substitute.For<Reeve.Application.Workloads.IWorkloadSessionDiagnosticsPruner>();
        pruner.PruneAsync(default).ReturnsForAnyArgs(Task.FromException<int>(new OperationCanceledException()));
        var service = Service(IdleReconciler(), diagnosticsPruner: pruner);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        var pass = () => service.RunOnceAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
    }
}
