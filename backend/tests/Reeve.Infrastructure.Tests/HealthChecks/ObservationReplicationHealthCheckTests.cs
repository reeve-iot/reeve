using AwesomeAssertions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.HealthChecks;
using Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.HealthChecks;

public sealed class ObservationReplicationHealthCheckTests
{
    private const string Workload = "test.workload";
    private static readonly long MiB = WorkloadObservationReplicationOptions.MiB;

    private readonly SettableTime _time = new();
    private readonly ObservationLocalSessions _owners;
    private readonly IObservationReaderHealth _readers = Substitute.For<IObservationReaderHealth>();
    private long _instances = 1;
    private int _counts;

    public ObservationReplicationHealthCheckTests()
    {
        _owners = new ObservationLocalSessions(_time);
        _readers.LastSuccessfulRoundAt.Returns(_ => _time.GetUtcNow());
        _readers.Readers().Returns([]);
    }

    [Fact]
    public async Task A_disabled_feature_is_healthy_without_reading_anything()
    {
        var result = await CheckAsync(Options(), replicated: false, multiReplica: true);

        result.Status.Should().Be(HealthStatus.Healthy);
        AssertNothingRead();
    }

    [Fact]
    public async Task A_single_replica_is_healthy_without_reading_anything()
    {
        var result = await CheckAsync(Options(), multiReplica: false);

        result.Status.Should().Be(HealthStatus.Healthy);
        AssertNothingRead();
    }

    [Fact]
    public async Task An_unset_flag_with_replication_on_is_judged_rather_than_waved_through()
    {
        var options = Options(maxmemory: 64 * MiB);
        _instances = 40;

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("MinShareBytes");
        result.Description.Should().Contain("Coordination:Clustered");
        result.Data["source"].ToString().Should().Contain("Coordination:Clustered");
    }

    [Fact]
    public async Task A_cluster_with_room_and_nothing_stuck_is_healthy()
    {
        var instance = Guid.NewGuid();
        TrackOwner(instance, complete: true, pausedFor: null);
        _readers.Readers().Returns([new ObservationReaderReport(Guid.NewGuid(), Workload, null, Restorable: true)]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task A_share_under_the_minimum_names_the_maxmemory_that_would_restore_it()
    {
        var options = Options(maxmemory: 64 * MiB);
        _instances = 40;
        var needed = ObservationBudget.MaxmemoryForMinShare(options, 40, 1);

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("MinShareBytes").And.Contain("40 instances")
            .And.Contain($"RedisMaxmemoryBytes to at least {needed}");
    }

    [Fact]
    public async Task A_share_under_the_minimum_with_an_explicit_total_names_the_total_that_would_restore_it()
    {
        var options = Options(total: 4 * MiB);
        _instances = 10;

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("MinShareBytes")
            .And.Contain($"TotalBudgetBytes to at least {ObservationBudget.TotalForMinShare(options, 10)}");
    }

    [Fact]
    public async Task A_share_under_the_minimum_past_the_derived_ceiling_names_the_total_not_a_maxmemory()
    {
        var options = Options(maxmemory: 1024 * MiB);
        _instances = 100;

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain($"TotalBudgetBytes to at least {100 * MiB}")
            .And.NotContain("RedisMaxmemoryBytes to at least");
    }

    [Fact]
    public async Task A_per_stream_budget_under_the_minimum_names_the_per_stream_budget()
    {
        var options = new WorkloadObservationReplicationOptions { PerStreamBudgetBytes = MiB / 2 };

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain($"PerStreamBudgetBytes to at least {MiB}");
    }

    [Fact]
    public async Task A_total_above_half_of_maxmemory_degrades()
    {
        var result = await CheckAsync(Options(total: 40 * MiB, maxmemory: 64 * MiB));

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("TotalBudgetBytes").And.Contain("half of RedisMaxmemoryBytes");
    }

    [Fact]
    public async Task A_writer_paused_on_oom_past_the_longest_retry_degrades_naming_its_instance()
    {
        var options = Options();
        var stuck = Guid.NewGuid();
        var recent = Guid.NewGuid();
        TrackOwner(stuck, complete: true, pausedFor: TimeSpan.FromSeconds(options.OomRetryMaxSeconds + 1));
        TrackOwner(recent, complete: true, pausedFor: TimeSpan.FromSeconds(options.OomRetryMaxSeconds - 1));

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("out of memory").And.Contain(stuck.ToString()).And.Contain(Workload)
            .And.NotContain(recent.ToString());
    }

    [Fact]
    public async Task A_reader_incomplete_for_longer_than_five_minutes_degrades_naming_its_instance()
    {
        var holed = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        var now = _time.GetUtcNow();
        _readers.Readers().Returns([
            new ObservationReaderReport(holed, Workload, now - TimeSpan.FromMinutes(6), Restorable: true),
            new ObservationReaderReport(fresh, Workload, now - TimeSpan.FromMinutes(4), Restorable: true),
        ]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("incomplete").And.Contain(holed.ToString()).And.NotContain(fresh.ToString());
    }

    [Fact]
    public async Task A_reader_incomplete_only_briefly_is_healthy()
    {
        _readers.Readers().Returns([
            new ObservationReaderReport(Guid.NewGuid(), Workload, _time.GetUtcNow() - TimeSpan.FromMinutes(4), Restorable: true),
        ]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task A_poll_loop_that_has_not_succeeded_past_the_longest_backoff_twice_over_degrades()
    {
        var options = PollingOptions();
        var threshold = ObservationReplicationHealthCheck.StalledAfter(options);
        threshold.Should().Be(ObservationReaderSchedule.MaxBackoff * 2);
        _readers.LastSuccessfulRoundAt.Returns(_time.GetUtcNow() - threshold - TimeSpan.FromSeconds(1));

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("poll loop");
    }

    [Fact]
    public async Task A_poll_loop_backing_off_after_a_failed_round_is_not_yet_stalled()
    {
        var options = PollingOptions();
        var threshold = ObservationReplicationHealthCheck.StalledAfter(options);
        _readers.LastSuccessfulRoundAt.Returns(_time.GetUtcNow() - threshold);

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task A_slow_poll_interval_stalls_after_ten_of_its_intervals()
    {
        var options = new WorkloadObservationReplicationOptions
        {
            ReaderMode = ObservationReaderMode.Polling,
            PollIntervalMilliseconds = 5_000,
        };
        ObservationReplicationHealthCheck.StalledAfter(options).Should().Be(options.PollInterval * 10);
        _readers.LastSuccessfulRoundAt.Returns(_time.GetUtcNow() - options.PollInterval * 11);

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
    }

    [Theory]
    [InlineData(ObservationReaderMode.Interrupt)]
    [InlineData(ObservationReaderMode.Adaptive)]
    public async Task A_non_polling_reader_between_two_full_rounds_is_not_stalled(ObservationReaderMode mode)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            ReaderMode = mode, IdlePollIntervalMilliseconds = 5_000,
        };
        _readers.LastSuccessfulRoundAt.Returns(_time.GetUtcNow() - TimeSpan.FromSeconds(20));

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Theory]
    [InlineData(ObservationReaderMode.Interrupt)]
    [InlineData(ObservationReaderMode.Adaptive)]
    public async Task A_non_polling_reader_silent_for_ten_idle_intervals_is_stalled(ObservationReaderMode mode)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            ReaderMode = mode, IdlePollIntervalMilliseconds = 5_000,
        };
        _readers.LastSuccessfulRoundAt.Returns(_time.GetUtcNow() - TimeSpan.FromSeconds(51));

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("poll loop");
    }

    [Fact]
    public async Task A_reader_suppressed_by_a_live_local_session_is_left_to_the_owner_side()
    {
        var owned = Guid.NewGuid();
        TrackOwner(owned, complete: true, pausedFor: null);
        _readers.Readers().Returns([
            new ObservationReaderReport(owned, Workload, _time.GetUtcNow() - TimeSpan.FromHours(1), Restorable: true),
        ]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Healthy, "the gap cannot close while this replica's own session is live");
        result.Description.Should().NotContain(owned.ToString());
    }

    [Fact]
    public async Task A_gap_no_checkpoint_can_close_is_reported_without_degrading()
    {
        var unrestorable = Guid.NewGuid();
        _readers.Readers().Returns([
            new ObservationReaderReport(unrestorable, Workload, _time.GetUtcNow() - TimeSpan.FromHours(1), Restorable: false),
        ]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Healthy, "a plugin that cannot restore a checkpoint is holed by design");
        result.Description.Should().Contain("cannot restore").And.Contain(unrestorable.ToString());
    }

    [Fact]
    public async Task A_gap_no_checkpoint_can_close_is_still_named_beside_a_real_trouble()
    {
        var unrestorable = Guid.NewGuid();
        var holed = Guid.NewGuid();
        _readers.Readers().Returns([
            new ObservationReaderReport(unrestorable, Workload, _time.GetUtcNow() - TimeSpan.FromHours(1), Restorable: false),
            new ObservationReaderReport(holed, Workload, _time.GetUtcNow() - TimeSpan.FromHours(1), Restorable: true),
        ]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("cannot restore").And.Contain(unrestorable.ToString()).And.Contain(holed.ToString());
    }

    [Fact]
    public async Task Many_troubled_instances_are_named_a_few_at_a_time()
    {
        var now = _time.GetUtcNow();
        var holed = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        _readers.Readers().Returns([.. holed.Select(id => new ObservationReaderReport(id, Workload, now - TimeSpan.FromHours(1), Restorable: true))]);

        var result = await CheckAsync(Options());

        result.Status.Should().Be(HealthStatus.Degraded);
        holed.Count(id => result.Description!.Contains(id.ToString(), StringComparison.Ordinal)).Should().Be(3);
        result.Description.Should().Contain("3 more");
    }

    [Fact]
    public async Task Every_trouble_at_once_is_still_only_degraded()
    {
        var options = Options(total: 40 * MiB, maxmemory: 64 * MiB);
        _instances = 100;
        TrackOwner(Guid.NewGuid(), complete: false, pausedFor: TimeSpan.FromHours(1));
        _readers.Readers().Returns([new ObservationReaderReport(Guid.NewGuid(), Workload, _time.GetUtcNow() - TimeSpan.FromHours(1), Restorable: true)]);
        _readers.LastSuccessfulRoundAt.Returns(_time.GetUtcNow() - TimeSpan.FromHours(1));

        var result = await CheckAsync(options);

        result.Status.Should().Be(HealthStatus.Degraded);
    }

    private async Task<HealthCheckResult> CheckAsync(WorkloadObservationReplicationOptions options, bool? replicated = null, bool multiReplica = true)
    {
        var mode = Substitute.For<IObservationReplicationMode>();
        var enabled = replicated ?? multiReplica;
        mode.Enabled.Returns(enabled);
        mode.Source.Returns(replicated.HasValue ? ObservationReplicationSettingSource.Explicit : ObservationReplicationSettingSource.Default);
        var shares = new ObservationShareProvider(_ =>
            {
                Interlocked.Increment(ref _counts);
                return Task.FromResult(_instances);
            }, Microsoft.Extensions.Options.Options.Create(options), _time, ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        if (enabled)
            await shares.RefreshAsync(CancellationToken.None);
        var counted = _counts;

        var check = new ObservationReplicationHealthCheck(mode, Microsoft.Extensions.Options.Options.Create(options), shares,
            _owners, _readers, _time);
        var result = await check.CheckHealthAsync(Context());

        _counts.Should().Be(counted, "the check asks Redis for nothing");
        result.Status.Should().NotBe(HealthStatus.Unhealthy);
        return result;
    }

    private void AssertNothingRead()
    {
        _counts.Should().Be(0);
        _ = _readers.DidNotReceive().LastSuccessfulRoundAt;
        _readers.DidNotReceive().Readers();
    }

    private void TrackOwner(Guid instance, bool complete, TimeSpan? pausedFor)
    {
        var session = Guid.NewGuid();
        _owners.Enter(instance, session);
        _owners.TrackOwner(instance, session, () => new ObservationOwnerReport(instance, Workload, complete, pausedFor));
    }

    private static WorkloadObservationReplicationOptions Options(long? total = null,
        long? maxmemory = null) =>
        new() { TotalBudgetBytes = total, RedisMaxmemoryBytes = maxmemory };

    private static WorkloadObservationReplicationOptions PollingOptions() =>
        new() { ReaderMode = ObservationReaderMode.Polling, PollIntervalMilliseconds = 250 };

    private static HealthCheckContext Context() =>
        new()
        {
            Registration = new HealthCheckRegistration("observation-replication", Substitute.For<IHealthCheck>(), null,
                ["degraded"]),
        };

    private sealed class SettableTime : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
