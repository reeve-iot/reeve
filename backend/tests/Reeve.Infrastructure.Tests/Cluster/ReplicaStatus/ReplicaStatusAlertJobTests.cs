using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Tests.Plugins;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReplicaStatusAlertJobTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider time = new(Start);

    private ReplicaStatusAlertJob Service(ReplicaStatusAlertReconciler reconciler, IWorkloadSessionDiagnosticsPruner? diagnosticsPruner = null, TimeProvider? clock = null) =>
        new(reconciler, diagnosticsPruner ?? Substitute.For<IWorkloadSessionDiagnosticsPruner>(), clock ?? time, NullLogger<ReplicaStatusAlertJob>.Instance);

    private static ReplicaStatusAlertReconciler Reconciler(IFleetReports? fleet = null, IOpenAlertReader? openAlerts = null) =>
        new(fleet ?? new FixedFleetReports(), Substitute.For<IPluginInstanceNames>(), Substitute.For<IAlertRegistry>(),
            openAlerts ?? Substitute.For<IOpenAlertReader>(), new FixedPoolAlertFacts(), Substitute.For<ISystemClock>(), NullLogger<ReplicaStatusAlertReconciler>.Instance);

    [Fact]
    public async Task Gateway_diagnostics_keep_being_pruned_after_the_wall_clock_steps_back()
    {
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        var steppable = new SteppableWallClock(time);
        var service = Service(Reconciler(), pruner, steppable);
        await service.RunOnceAsync(CancellationToken.None);

        steppable.Offset = -TimeSpan.FromDays(190);
        time.Advance(ReplicaStatusAlertJob.PruneInterval);
        await service.RunOnceAsync(CancellationToken.None);

        await pruner.Received(2).PruneAsync(Arg.Any<CancellationToken>());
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
    public async Task The_job_passes_on_each_interval_until_stop_and_a_new_tenure_prunes_at_its_first_pass()
    {
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        var job = Service(Reconciler(), pruner);

        for (var tenure = 1; tenure <= 2; tenure++)
        {
            await Tenure(job, pruner, tenure);

            await pruner.Received(tenure).PruneAsync(Arg.Any<CancellationToken>());
        }
    }

    private sealed record Tenures(ReplicaStatusAlertJob Job, IAlertRegistry Registry, FixedPoolAlertFacts Facts, IWorkloadSessionDiagnosticsPruner Pruner);

    private Tenures PoolJob(IReadOnlyList<OpenAlertRef> open)
    {
        var registry = Substitute.For<IAlertRegistry>();
        registry.ClearAsync(default!, default, default, default).ReturnsForAnyArgs(true);
        var reader = Substitute.For<IOpenAlertReader>();
        reader.ListOpenAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(open));
        var facts = new FixedPoolAlertFacts();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(_ => time.GetUtcNow());
        var reconciler = new ReplicaStatusAlertReconciler(new FixedFleetReports(), Substitute.For<IPluginInstanceNames>(), registry, reader, facts, clock, NullLogger<ReplicaStatusAlertReconciler>.Instance);
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        return new Tenures(Service(reconciler, pruner), registry, facts, pruner);
    }

    private Task Tenure(Tenures rig, int number) => Tenure(rig.Job, rig.Pruner, number);

    private async Task Tenure(ReplicaStatusAlertJob job, IWorkloadSessionDiagnosticsPruner pruner, int number)
    {
        using var stop = new CancellationTokenSource();
        var run = job.RunAsync(new TestOwnedContext(ReplicaStatusAlertJob.Key), stop.Token);
        run.IsCompleted.Should().BeFalse();
        time.Advance(ReplicaStatusAlertJob.Interval);
        await Spin.UntilAsync(() => pruner.ReceivedCalls().Count() >= number, TimeSpan.FromSeconds(30));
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
    public async Task The_maintenance_pass_prunes_gateway_diagnostics_once_an_hour()
    {
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        var service = Service(Reconciler(), pruner);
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
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        var service = Service(Reconciler(openAlerts: openAlerts), pruner);
        await service.RunOnceAsync(CancellationToken.None);

        await pruner.Received(1).PruneAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_timeout_in_one_step_does_not_skip_the_step_after_it()
    {
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        pruner.PruneAsync(default).ReturnsForAnyArgs(Task.FromException<int>(new TaskCanceledException("timed out")));
        var service = Service(Reconciler(new FixedFleetReports { Failure = new TaskCanceledException("timed out") }), pruner);

        var pass = () => service.RunOnceAsync(CancellationToken.None);

        await pass.Should().NotThrowAsync("a step's timeout is that step failing");
        await pruner.Received(1).PruneAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_in_a_step_still_ends_the_pass()
    {
        var pruner = Substitute.For<IWorkloadSessionDiagnosticsPruner>();
        pruner.PruneAsync(default).ReturnsForAnyArgs(Task.FromException<int>(new OperationCanceledException()));
        var service = Service(Reconciler(), pruner);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        var pass = () => service.RunOnceAsync(stop.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
    }
}
