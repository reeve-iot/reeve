using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationMetricsTests : IDisposable
{
    private const string OtherWorkload = "other.workload";
    private static readonly Guid Holder = Guid.NewGuid();
    private const long MiB = WorkloadObservationReplicationOptions.MiB;

    private readonly ObservationMeterProbe _probe = new();
    private readonly ManualTimers _time = new();

    public void Dispose() => _probe.Dispose();

    [Fact]
    public async Task Entering_the_dispatch_gate_records_the_wait_under_the_workload_label()
    {
        var gate = Gate();
        var instance = Guid.NewGuid();

        using (await gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None))
        {
        }

        var waits = _probe.Seen(ObservationMetrics.DispatchGateWaitSeconds);
        waits.Should().ContainSingle();
        waits[0].Tag("workload").Should().Be(ObservationTestTelemetry.Workload);
        waits[0].Value.Should().BeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public void Publish_delay_is_recorded_in_seconds_under_the_workload_label()
    {
        _probe.Metrics.PublishDelay(ObservationTestTelemetry.Workload, TimeSpan.FromMilliseconds(750));

        var seen = _probe.Seen(ObservationMetrics.PublishDelaySeconds);
        seen.Should().ContainSingle();
        seen[0].Value.Should().Be(0.75);
        seen[0].Tag("workload").Should().Be(ObservationTestTelemetry.Workload);
    }

    [Fact]
    public void Publish_delay_of_a_workload_with_no_id_is_not_recorded()
    {
        _probe.Metrics.PublishDelay(string.Empty, TimeSpan.FromSeconds(1));

        _probe.Seen(ObservationMetrics.PublishDelaySeconds).Should().BeEmpty();
    }

    [Fact]
    public async Task A_holder_given_up_on_counts_a_gate_timeout()
    {
        var gate = Gate();
        var instance = Guid.NewGuid();
        var held = await gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var waiter = gate.EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None).AsTask();

        _time.FireAll();
        using var lease = await waiter;

        _probe.Total(ObservationMetrics.DispatchGateTimeoutsTotal).Should().Be(1);
        held.Dispose();
    }

    [Fact]
    public async Task A_derived_total_under_its_ceiling_reports_the_maxmemory_that_would_restore_the_minimum()
    {
        var options = Budget(maxmemory: 64 * MiB);
        const int replicas = 1;

        await Shares(options, instances: 40).RefreshAsync(CancellationToken.None);
        _probe.Collect();

        _probe.Latest(ObservationMetrics.ShareBelowMinGauge).Should().ContainSingle().Which.Value.Should().Be(1);
        var streams = 40 * MiB + replicas * options.ReaderMaxReplyBytes;
        Needed(ObservationMetrics.MaxmemoryKnob).Should().Be(streams * 5 + 100);
        Needed(ObservationMetrics.TotalBudgetKnob).Should().Be(0);
        Needed(ObservationMetrics.PerStreamBudgetKnob).Should().Be(0);
    }

    [Fact]
    public async Task A_derived_total_held_at_its_ceiling_reports_the_total_not_a_maxmemory()
    {
        var options = Budget(maxmemory: 1024 * MiB);

        await Shares(options, instances: 100).RefreshAsync(CancellationToken.None);
        _probe.Collect();

        _probe.Latest(ObservationMetrics.ShareBelowMinGauge).Should().ContainSingle().Which.Value.Should().Be(1);
        Needed(ObservationMetrics.TotalBudgetKnob).Should().Be(100 * MiB, "no maxmemory lifts a total past its ceiling");
        Needed(ObservationMetrics.MaxmemoryKnob).Should().Be(0);
    }

    [Fact]
    public async Task An_explicit_total_too_small_for_the_minimum_reports_the_total_that_would_restore_it()
    {
        var options = Budget(total: 4 * MiB, maxmemory: 1024 * MiB);

        await Shares(options, instances: 16).RefreshAsync(CancellationToken.None);
        _probe.Collect();

        Needed(ObservationMetrics.TotalBudgetKnob).Should().Be(16 * MiB);
        Needed(ObservationMetrics.MaxmemoryKnob).Should().Be(0, "an explicit total ignores maxmemory");
    }

    [Fact]
    public async Task A_derived_total_with_no_known_maxmemory_reports_the_total()
    {
        await Shares(Budget(), instances: 100).RefreshAsync(CancellationToken.None);
        _probe.Collect();

        Needed(ObservationMetrics.TotalBudgetKnob).Should().Be(100 * MiB);
        Needed(ObservationMetrics.MaxmemoryKnob).Should().Be(0);
    }

    [Fact]
    public async Task A_per_stream_budget_under_the_minimum_reports_the_per_stream_budget()
    {
        var options = new WorkloadObservationReplicationOptions
        {
            PerStreamBudgetBytes = MiB / 2,
        };

        await Shares(options, instances: 1).RefreshAsync(CancellationToken.None);
        _probe.Collect();

        Needed(ObservationMetrics.PerStreamBudgetKnob).Should().Be(MiB);
        Needed(ObservationMetrics.TotalBudgetKnob).Should().Be(0);
        Needed(ObservationMetrics.MaxmemoryKnob).Should().Be(0);
    }

    [Fact]
    public async Task A_roomy_budget_reports_nothing_to_raise()
    {
        await Shares(Budget(total: 64 * MiB), instances: 2).RefreshAsync(CancellationToken.None);
        _probe.Collect();

        _probe.Latest(ObservationMetrics.ShareBelowMinGauge).Should().ContainSingle().Which.Value.Should().Be(0);
        var needed = _probe.Latest(ObservationMetrics.BudgetNeededBytesGauge);
        needed.Select(m => m.Tag("knob")).Should().BeEquivalentTo(
            [ObservationMetrics.MaxmemoryKnob, ObservationMetrics.TotalBudgetKnob, ObservationMetrics.PerStreamBudgetKnob]);
        needed.Should().NotBeEmpty().And.OnlyContain(m => m.Value == 0);
    }

    [Fact]
    public void The_bytes_gauges_report_per_workload_and_drop_an_instance_that_ended()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _probe.Metrics.Measured(first, Holder, ObservationTestTelemetry.Workload, 100, 4096);
        _probe.Metrics.Measured(second, Holder, ObservationTestTelemetry.Workload, 400, 4096);
        _probe.Metrics.Measured(Guid.NewGuid(), Holder, OtherWorkload, 7, 1024);

        _probe.Collect();
        Value(ObservationMetrics.BytesGauge, ObservationTestTelemetry.Workload).Should().Be(500);
        Value(ObservationMetrics.BytesGauge, OtherWorkload).Should().Be(7);
        Value(ObservationMetrics.ShareBytesGauge, ObservationTestTelemetry.Workload).Should().Be(4096);

        _probe.Metrics.ForgetMeasured(second, Holder);
        _probe.Collect(fresh: true);
        Value(ObservationMetrics.BytesGauge, ObservationTestTelemetry.Workload).Should().Be(100);
    }

    [Fact]
    public void The_incomplete_gauge_counts_instances_per_workload_and_side()
    {
        var owner = Guid.NewGuid();
        var replica = Guid.NewGuid();
        _probe.Metrics.Incomplete(ObservationMetrics.OwnerSide, owner, Holder, ObservationTestTelemetry.Workload, true);
        _probe.Metrics.Incomplete(ObservationMetrics.ReplicaSide, replica, Holder, ObservationTestTelemetry.Workload, false);

        _probe.Collect();

        var latest = _probe.Latest(ObservationMetrics.IncompleteGauge);
        latest.Single(m => m.Tag("side") == ObservationMetrics.OwnerSide).Value.Should().Be(1);
        latest.Single(m => m.Tag("side") == ObservationMetrics.ReplicaSide).Value.Should().Be(0);

        _probe.Metrics.ForgetIncomplete(ObservationMetrics.OwnerSide, owner, Holder);
        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().NotContain(m => m.Tag("side") == ObservationMetrics.OwnerSide);
    }

    [Fact]
    public void An_older_session_ending_never_erases_or_overwrites_what_the_newer_one_reports()
    {
        var instance = Guid.NewGuid();
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        _probe.Metrics.Incomplete(ObservationMetrics.OwnerSide, instance, older, ObservationTestTelemetry.Workload, false);
        _probe.Metrics.Incomplete(ObservationMetrics.OwnerSide, instance, newer, ObservationTestTelemetry.Workload, true);
        _probe.Metrics.Incomplete(ObservationMetrics.OwnerSide, instance, older, ObservationTestTelemetry.Workload, false);
        _probe.Metrics.ForgetIncomplete(ObservationMetrics.OwnerSide, instance, older);

        _probe.Collect();

        _probe.Latest(ObservationMetrics.IncompleteGauge).Single(m => m.Tag("side") == ObservationMetrics.OwnerSide)
            .Value.Should().Be(1, "the newer session still reports its view holed");
    }

    [Fact]
    public void Two_sessions_of_one_holed_instance_count_it_once()
    {
        var instance = Guid.NewGuid();
        const string owner = ObservationMetrics.OwnerSide;
        _probe.Metrics.Incomplete(owner, instance, Guid.NewGuid(), ObservationTestTelemetry.Workload, true);
        _probe.Metrics.Incomplete(owner, instance, Guid.NewGuid(), ObservationTestTelemetry.Workload, true);

        _probe.Collect();

        _probe.Latest(ObservationMetrics.IncompleteGauge).Single(m => m.Tag("side") == ObservationMetrics.OwnerSide)
            .Value.Should().Be(1, "the gauge counts instances, not the sessions that report them");
    }

    [Fact]
    public void An_older_writer_ending_leaves_the_bytes_the_newer_one_measured()
    {
        var instance = Guid.NewGuid();
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        _probe.Metrics.Measured(instance, older, ObservationTestTelemetry.Workload, 100, 4096);
        _probe.Metrics.Measured(instance, newer, ObservationTestTelemetry.Workload, 300, 4096);

        _probe.Metrics.ForgetMeasured(instance, older);
        _probe.Collect();

        Value(ObservationMetrics.BytesGauge, ObservationTestTelemetry.Workload).Should().Be(300);
    }

    [Fact]
    public void The_paused_gauge_rises_with_a_pause_and_falls_with_a_resume()
    {
        _probe.Metrics.WriterPaused(ObservationMetrics.OomReason, paused: true);
        _probe.Total(ObservationMetrics.WriterPausedGauge).Should().Be(1);
        _probe.Seen(ObservationMetrics.WriterPausedGauge)[0].Tag("reason").Should().Be(ObservationMetrics.OomReason);

        _probe.Metrics.WriterPaused(ObservationMetrics.OomReason, paused: false);

        _probe.Total(ObservationMetrics.WriterPausedGauge).Should().Be(0);
    }

    [Fact]
    public async Task A_decision_that_did_not_commit_counts_one_retry_per_attempt_under_its_operation()
    {
        using var connection = new ObservationRedisConnection(Substitute.For<IConnectionMultiplexer>());
        var transactions = new ObservationTransactions(connection, _probe.Metrics);
        var attempts = 0;

        var value = await transactions.RetryAsync(Guid.NewGuid(), "append",
            () => Task.FromResult((++attempts > 2, attempts)), CancellationToken.None);

        value.Should().Be(3);
        var retries = _probe.Seen(ObservationMetrics.TransactionRetriesTotal);
        retries.Should().HaveCount(2).And.OnlyContain(m => m.Tag("operation") == "append");
    }

    [Fact]
    public void An_instrument_with_no_workload_id_records_nothing_rather_than_an_empty_label()
    {
        _probe.Metrics.Appended(string.Empty, "state");
        _probe.Metrics.Gap(string.Empty, "cold-start");
        _probe.Metrics.Measured(Guid.NewGuid(), Holder, string.Empty, 10, 20);
        _probe.Collect();

        _probe.Seen(ObservationMetrics.AppendedTotal).Should().BeEmpty();
        _probe.Seen(ObservationMetrics.GapsTotal).Should().BeEmpty();
        _probe.Seen(ObservationMetrics.BytesGauge).Should().BeEmpty();
    }

    [Fact]
    public async Task No_instrument_is_ever_labelled_with_a_workload_instance_id()
    {
        var instance = Guid.NewGuid();
        var metrics = _probe.Metrics;
        metrics.Appended(ObservationTestTelemetry.Workload, "state");
        metrics.Gap(ObservationTestTelemetry.Workload, "cold-start");
        metrics.TransactionRetry("append");
        metrics.SupersededClose(ObservationTestTelemetry.Workload, ObservationSessionWriter.PendingPath);
        metrics.Taint(ObservationSweeper.NotReplicatingSource);
        metrics.BehindOwner(ObservationTestTelemetry.Workload, TimeSpan.FromSeconds(2));
        metrics.Handover(ObservationTestTelemetry.Workload, ObservationHandover.CleanOutcome, TimeSpan.FromSeconds(1));
        metrics.CheckpointWritten(ObservationTestTelemetry.Workload, 256);
        metrics.CheckpointRead(ObservationTestTelemetry.Workload, TimeSpan.FromSeconds(5));
        metrics.WriterPaused(ObservationMetrics.OomReason, paused: true);
        metrics.Measured(instance, Holder, ObservationTestTelemetry.Workload, 10, 20);
        metrics.Incomplete(ObservationMetrics.ReplicaSide, instance, Holder, ObservationTestTelemetry.Workload, true);
        using (await Gate().EnterAsync(instance, ObservationTestTelemetry.Workload, CancellationToken.None))
        {
        }

        _probe.Collect();

        _probe.TagValues().Should().NotBeEmpty();
        _probe.TagValues().Should().NotBeEmpty().And.OnlyContain(value => !IsInstanceId(value));
    }

    [Fact]
    public void A_reader_round_is_counted_by_its_kind_and_cause()
    {
        _probe.Metrics.ReaderRound("dirty", "hint");

        var seen = _probe.Seen(ObservationMetrics.ReaderRoundsTotal);
        seen.Should().ContainSingle();
        seen[0].Tag("kind").Should().Be("dirty");
        seen[0].Tag("cause").Should().Be("hint");
    }

    [Fact]
    public void A_published_hint_is_counted_under_its_workload_and_one_without_a_workload_is_not()
    {
        _probe.Metrics.HintPublished(ObservationTestTelemetry.Workload);
        _probe.Metrics.HintPublished(string.Empty);

        _probe.Total(ObservationMetrics.HintsPublishedTotal).Should().Be(1);
        _probe.Seen(ObservationMetrics.HintsPublishedTotal)[0].Tag("workload").Should().Be(ObservationTestTelemetry.Workload);
    }

    [Fact]
    public void The_reader_mode_gauge_reports_nothing_until_a_loop_runs_and_then_only_its_latest_state()
    {
        _probe.Collect(fresh: true);
        _probe.Latest(ObservationMetrics.ReaderModeGauge).Should().BeEmpty("a replica that runs no reader reports no mode");

        _probe.Metrics.ReaderMode("adaptive", "busy");
        _probe.Metrics.ReaderMode("adaptive", "idle");
        _probe.Collect(fresh: true);

        var latest = _probe.Latest(ObservationMetrics.ReaderModeGauge);
        latest.Should().ContainSingle();
        latest[0].Tag("mode").Should().Be("adaptive");
        latest[0].Tag("state").Should().Be("idle");
        latest[0].Value.Should().Be(1);
    }

    private ObservationDispatchGate Gate() =>
        new(Options.Create(new WorkloadObservationReplicationOptions()), _time, _probe.Metrics,
            NullLogger<ObservationDispatchGate>.Instance);

    private ObservationShareProvider Shares(WorkloadObservationReplicationOptions options, long instances) =>
        new(_ => Task.FromResult(instances), Options.Create(options), _time, _probe.Metrics, NullLogger<ObservationShareProvider>.Instance);

    private static bool IsInstanceId(string value) => Guid.TryParse(value, out _);

    private static WorkloadObservationReplicationOptions Budget(long? total = null, long? maxmemory = null) =>
        new() { TotalBudgetBytes = total, RedisMaxmemoryBytes = maxmemory, MinShareBytes = MiB };

    private double Needed(string knob) =>
        _probe.Latest(ObservationMetrics.BudgetNeededBytesGauge).Single(m => m.Tag("knob") == knob).Value;

    private double Value(string instrument, string workloadId) =>
        _probe.Latest(instrument).Single(m => m.Tag("workload") == workloadId).Value;

    private sealed class ManualTimers : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            lock (_timers) _timers.Add(timer);
            return timer;
        }

        public void FireAll()
        {
            List<ManualTimer> due;
            lock (_timers)
            {
                due = [.. _timers];
                _timers.Clear();
            }

            foreach (var timer in due) timer.Fire();
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            private int _fired;

            public void Fire()
            {
                if (Interlocked.Exchange(ref _fired, 1) == 0) callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
