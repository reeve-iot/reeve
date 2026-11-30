using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using StackExchange.Redis;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationSweepTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis), IAsyncLifetime
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private readonly IWorkloadSessionRegistry _sessions = Substitute.For<IWorkloadSessionRegistry>();
    private readonly ManualTime _time = new(DateTimeOffset.UnixEpoch.AddYears(56));
    private readonly ObservationMeterProbe _probe = new();

    protected override int? OwnDatabase => 9;

    public new async ValueTask DisposeAsync()
    {
        _probe.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task A_dormant_closed_instance_is_forgotten_and_leaves_the_set()
    {
        await OpenAndCloseAsync(Instance, A);
        await Store.RegisterInstanceAsync(Instance);
        await AgeTheCloseAsync(Instance, TimeSpan.FromHours(25));
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse();
        (await Db.KeyExistsAsync(ObservationKeys.Stream(Instance))).Should().BeFalse();
        (await Store.ReadInstanceSetAsync()).Should().NotContain(Instance);
        sweeper.Forgotten.Should().Be(1);
    }

    [Fact]
    public async Task An_instance_whose_close_is_younger_than_the_dormancy_is_kept()
    {
        await OpenAndCloseAsync(Instance, A);
        await Store.RegisterInstanceAsync(Instance);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeTrue();
        (await Store.ReadInstanceSetAsync()).Should().Contain(Instance);
        sweeper.Forgotten.Should().Be(0);
    }

    [Fact]
    public async Task A_dormant_reservation_that_never_opened_is_forgotten()
    {
        var gen = await Store.ReserveGenerationAsync(Instance, A);
        await Db.HashSetAsync(ObservationKeys.Cur(Instance), "nextGen", gen - (long)TimeSpan.FromHours(25).TotalMilliseconds);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse();
        sweeper.Forgotten.Should().Be(1);
    }

    [Fact]
    public async Task A_fresh_reservation_is_kept_and_never_counted_in_the_set()
    {
        await Store.ReserveGenerationAsync(Instance, A);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeTrue();
        (await Store.ReadInstanceSetAsync()).Should().NotContain(Instance, "a reservation stores no bytes");
        sweeper.Forgotten.Should().Be(0);
    }

    [Fact]
    public async Task Keys_whose_cursor_is_gone_are_forgotten()
    {
        await Db.StreamAddAsync(ObservationKeys.Stream(Instance), "f", "v");
        await Db.HashSetAsync(ObservationKeys.Checkpoint(Instance), "bytes", 1);
        await Db.StringSetAsync(ObservationKeys.Memory(Instance), 1);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.All(Instance))).Should().Be(0);
        sweeper.OrphansForgotten.Should().Be(1);
    }

    [Fact]
    public async Task A_pass_forgets_a_bounded_number_of_orphans_and_the_next_carries_on()
    {
        var orphans = Enumerable.Range(0, ObservationSweeper.MaxOrphansPerPass + 1).Select(_ => NewInstance()).ToList();
        var batch = Db.CreateBatch();
        var writes = orphans.Select(id => batch.StringSetAsync(ObservationKeys.Memory(id), 1)).ToList();
        batch.Execute();
        await Task.WhenAll(writes);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.OrphansForgotten.Should().Be(ObservationSweeper.MaxOrphansPerPass);
        (await Store.ScanCursorsAsync()).Orphans.Should().ContainSingle();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.OrphansForgotten.Should().Be(ObservationSweeper.MaxOrphansPerPass + 1);
        (await Store.ScanCursorsAsync()).Orphans.Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_reopened_is_put_back_in_the_set_when_forget_refuses()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.RegisterInstanceAsync(Instance);
        var sweeper = Sweeper();

        var forgotten = await sweeper.ForgetDormantAsync(Instance, wasMember: true, CancellationToken.None);

        forgotten.Should().BeFalse();
        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeTrue();
        (await Store.ReadInstanceSetAsync()).Should().Contain(Instance);
        sweeper.Forgotten.Should().Be(0);
    }

    [Fact]
    public async Task A_member_is_put_back_in_the_set_when_forget_throws()
    {
        var broken = NewInstance();
        await Db.StringSetAsync(ObservationKeys.Cur(broken), "not a cursor");
        await Store.RegisterInstanceAsync(broken);
        var sweeper = Sweeper();

        var forget = () => sweeper.ForgetDormantAsync(broken, wasMember: true, CancellationToken.None);

        await forget.Should().ThrowAsync<RedisServerException>();
        (await Store.ReadInstanceSetAsync()).Should().Contain(broken, "a forget that did not happen must not cost the member");
    }

    [Fact]
    public async Task A_member_whose_session_reopened_with_opt_off_keeps_its_place_in_the_set()
    {
        await OpenAndCloseAsync(Instance, A);
        await Store.RegisterInstanceAsync(Instance);
        await Store.OpenAsync(Instance, B, null, ObservationOptIn.OffOpt, force: false);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Store.ReadInstanceSetAsync()).Should().Contain(Instance, "what the earlier session wrote still takes a share");
        sweeper.Removed.Should().Be(0);
    }

    [Fact]
    public async Task A_cursor_that_replicates_nothing_is_never_added_to_the_set()
    {
        await Store.OpenAsync(Instance, A, null, "off", force: false);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Store.ReadInstanceSetAsync()).Should().NotContain(Instance);
        sweeper.Reconciled.Should().Be(0);
    }

    [Fact]
    public async Task A_scanned_cursor_is_added_to_the_set_and_a_member_without_one_is_dropped()
    {
        var gone = NewInstance();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.RegisterInstanceAsync(gone);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        var set = await Store.ReadInstanceSetAsync();
        set.Should().Contain(Instance);
        set.Should().NotContain(gone);
        sweeper.Reconciled.Should().Be(1);
        sweeper.Removed.Should().Be(1);
    }

    [Fact]
    public async Task A_member_is_kept_while_the_scan_could_not_reach_every_endpoint()
    {
        var gone = NewInstance();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.RegisterInstanceAsync(Instance);
        await Store.RegisterInstanceAsync(gone);
        var partial = Owned(await ConnectionMultiplexer.ConnectAsync(Configuration("127.0.0.1:1")));
        var sweeper = Sweeper(store: new RedisObservationStore(partial, _probe.Metrics, NullLogger<RedisObservationStore>.Instance));

        await sweeper.SweepAsync(CancellationToken.None);

        (await Store.ReadInstanceSetAsync()).Should().Contain(gone, "its cursor may live on the endpoint the scan missed");
        sweeper.Removed.Should().Be(0);
    }

    [Fact]
    public async Task No_member_is_removed_when_the_scan_found_no_cursor_at_all()
    {
        var gone = NewInstance();
        await Store.RegisterInstanceAsync(gone);
        await Store.RegisterInstanceAsync(Instance);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        (await Store.ReadInstanceSetAsync()).Should().Contain([gone, Instance], "an empty scan is more likely wrong than true");
        sweeper.Removed.Should().Be(0);
    }

    [Fact]
    public async Task A_member_the_scan_missed_is_kept_while_its_cursor_still_exists()
    {
        var other = NewInstance();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.OpenAsync(other, A, null, "opt-hash", force: false);
        await Store.RegisterInstanceAsync(Instance);
        await Store.RegisterInstanceAsync(other);
        var scan = await Store.ScanCursorsAsync();
        var missed = scan with { Instances = [.. scan.Instances.Where(s => s.InstanceId != Instance)] };
        var sweeper = Sweeper();

        await sweeper.ReconcileAsync(missed, [Instance, other], CancellationToken.None);

        (await Store.ReadInstanceSetAsync()).Should().Contain(Instance, "its cursor was checked directly before removal");
        sweeper.Removed.Should().Be(0);
    }

    [Fact]
    public async Task A_quiet_instance_is_trimmed_to_its_share()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        for (var q = 1; q <= 40; q++)
            await Store.AppendAsync(Instance, A, [Data(q, payloadBytes: 8 * 1024)], assignedQ: q, shareBytes: 8 * MiB);
        var share = 64 * WorkloadObservationReplicationOptions.KiB;
        (await MeasuredBytesAsync()).Should().BeGreaterThan(share, "the writer was given a share it never exceeded");
        var sweeper = Sweeper(Tuned(perStreamBudgetBytes: share));

        await sweeper.SweepAsync(CancellationToken.None);

        (await MeasuredBytesAsync()).Should().BeLessThanOrEqualTo(share);
        sweeper.Trimmed.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task An_instance_well_under_its_share_is_left_alone()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.Trimmed.Should().Be(0, "its last measurement already says it fits");
    }

    [Fact]
    public async Task A_cursor_that_replicates_nothing_is_never_trimmed()
    {
        await Store.OpenAsync(Instance, A, null, "off", force: false);
        for (var i = 0; i < 40; i++)
            await Db.StreamAddAsync(ObservationKeys.Stream(Instance), "f", new string('x', 8 * 1024));
        var length = await Db.StreamLengthAsync(ObservationKeys.Stream(Instance));
        var sweeper = Sweeper(Tuned(perStreamBudgetBytes: 64 * WorkloadObservationReplicationOptions.KiB));

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.Trimmed.Should().Be(0);
        (await Db.StreamLengthAsync(ObservationKeys.Stream(Instance))).Should().Be(length);
    }

    [Fact]
    public async Task What_an_earlier_session_left_over_the_share_is_trimmed_after_an_opt_off_reopen()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        for (var q = 1; q <= 40; q++)
            await Store.AppendAsync(Instance, A, [Data(q, payloadBytes: 8 * 1024)], assignedQ: q, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, lastAssignedQ: 40);
        await Store.OpenAsync(Instance, B, null, "off", force: false);
        var share = 64 * WorkloadObservationReplicationOptions.KiB;
        var sweeper = Sweeper(Tuned(perStreamBudgetBytes: share));

        await sweeper.SweepAsync(CancellationToken.None);

        (await MeasuredBytesAsync()).Should().BeLessThanOrEqualTo(share);
        sweeper.Trimmed.Should().Be(1);
    }

    [Fact]
    public async Task An_owner_that_holds_presence_but_never_opened_is_tainted_once_and_its_successor_opens_unclean()
    {
        await OpenAndCloseAsync(Instance, A);
        Presence(Instance, B);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.Taints.Should().Be(0, "a mismatch shorter than the grace is a handover in progress");
        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().BeEmpty();

        _time.Advance(TimeSpan.FromSeconds(30));
        await sweeper.SweepAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(30));
        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.Taints.Should().Be(1, "an episode that stands for an hour must not be tainted every pass");
        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().Be(B.ToString("N"));
        _probe.Seen(ObservationMetrics.TaintsTotal).Should().ContainSingle()
            .Which.Tag("source").Should().Be("not_replicating");

        var opened = await Store.OpenAsync(Instance, B, null, "opt-hash", force: false);
        opened.Status.Should().Be(ObservationOpenStatus.Opened);
        opened.PriorClosed.Should().BeFalse();
    }

    [Fact]
    public async Task An_owner_that_is_replicating_is_never_tainted()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        Presence(Instance, A);
        var sweeper = Sweeper();

        for (var pass = 0; pass < 4; pass++)
        {
            await sweeper.SweepAsync(CancellationToken.None);
            _time.Advance(TimeSpan.FromSeconds(60));
        }

        sweeper.Taints.Should().Be(0);
        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().BeEmpty();
        await Store.CloseAsync(Instance, A, lastAssignedQ: 1);
        (await Store.OpenAsync(Instance, B, null, "opt-hash", force: false)).PriorClosed.Should().BeTrue(
            "nothing marked the chain, so the clean close is what its successor records");
    }

    [Fact]
    public async Task An_owner_that_opens_before_the_grace_runs_out_is_never_tainted()
    {
        await OpenAndCloseAsync(Instance, A);
        Presence(Instance, B);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);
        await Store.OpenAsync(Instance, B, null, "opt-hash", force: false);
        _time.Advance(TimeSpan.FromSeconds(60));
        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.Taints.Should().Be(0);
        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_alive_key_taints_every_instance_in_the_set_exactly_once()
    {
        var second = NewInstance();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Store.OpenAsync(second, A, null, "opt-hash", force: false);
        await Store.RegisterInstanceAsync(Instance);
        await Store.RegisterInstanceAsync(second);
        await Db.KeyDeleteAsync(ObservationKeys.Alive);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.AliveLostTaints.Should().Be(2);
        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().Be("*");
        (await Store.ReadCursorAsync(second))!.Tainted.Should().Be("*");
        (await Db.KeyTimeToLiveAsync(ObservationKeys.Alive)).Should().NotBeNull();

        _time.Advance(TimeSpan.FromSeconds(60));
        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.AliveLostTaints.Should().Be(2, "the refreshed key says the gap is over");
        var taints = _probe.Seen(ObservationMetrics.TaintsTotal);
        taints.Should().HaveCount(2).And.OnlyContain(m => m.Tag("source") == "alive_lost");
    }

    [Fact]
    public async Task A_gap_is_still_seen_by_the_next_leader_when_this_pass_could_not_taint()
    {
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Db.KeyDeleteAsync(ObservationKeys.Alive);
        await Db.StringSetAsync(ObservationKeys.Instances, "not a set");

        await Sweeper().SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Alive)).Should().BeFalse("nothing was tainted, so the gap must still show");
        await Db.KeyDeleteAsync(ObservationKeys.Instances);
        await Store.RegisterInstanceAsync(Instance);

        await Sweeper().SweepAsync(CancellationToken.None);

        (await Store.ReadCursorAsync(Instance))!.Tainted.Should().Be("*");
        (await Db.KeyExistsAsync(ObservationKeys.Alive)).Should().BeTrue();
    }

    [Fact]
    public async Task A_member_whose_taint_failed_after_a_gap_is_tainted_by_a_later_pass()
    {
        var broken = NewInstance();
        await Store.OpenAsync(Instance, A, null, "opt-hash", force: false);
        await Db.StringSetAsync(ObservationKeys.Cur(broken), "not a cursor");
        await Store.RegisterInstanceAsync(Instance);
        await Store.RegisterInstanceAsync(broken);
        await Db.KeyDeleteAsync(ObservationKeys.Alive);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.AliveLostTaints.Should().Be(1);
        await Db.KeyDeleteAsync(ObservationKeys.Cur(broken));
        await Store.OpenAsync(broken, A, null, "opt-hash", force: false);
        await Store.RegisterInstanceAsync(broken);

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.AliveLostTaints.Should().Be(2);
        (await Store.ReadCursorAsync(broken))!.Tainted.Should().Be("*");
        await sweeper.SweepAsync(CancellationToken.None);
        sweeper.AliveLostTaints.Should().Be(2, "a taint that landed is not retried");
    }

    [Fact]
    public async Task A_tainted_chain_opens_its_successor_unclean_after_a_gap_in_the_feature()
    {
        await OpenAndCloseAsync(Instance, A);
        await Store.RegisterInstanceAsync(Instance);
        await Db.KeyDeleteAsync(ObservationKeys.Alive);

        await Sweeper().SweepAsync(CancellationToken.None);

        (await Store.OpenAsync(Instance, B, null, "opt-hash", force: false)).PriorClosed.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Nothing_is_swept_when_replication_is_disabled(bool enabled, bool multiReplica)
    {
        await OpenAndCloseAsync(Instance, A);
        await Store.RegisterInstanceAsync(Instance);
        await AgeTheCloseAsync(Instance, TimeSpan.FromHours(25));
        await Db.KeyDeleteAsync(ObservationKeys.Alive);
        var sweeper = Sweeper(Tuned(enabled: enabled), multiReplica);

        await sweeper.SweepAsync(CancellationToken.None);

        (await Db.KeyExistsAsync(ObservationKeys.Alive)).Should().BeFalse();
        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeTrue();
        sweeper.Sweeps.Should().Be(0);
        await _sessions.DidNotReceiveWithAnyArgs().GetAllAsync(default);
    }

    [Fact]
    public async Task A_pass_carries_on_after_an_instance_that_cannot_be_read()
    {
        await OpenAndCloseAsync(Instance, A);
        await Store.RegisterInstanceAsync(Instance);
        await AgeTheCloseAsync(Instance, TimeSpan.FromHours(25));
        var wrongType = NewInstance();
        await Db.StringSetAsync(ObservationKeys.Stream(wrongType), "not a stream");
        await Db.HashSetAsync(ObservationKeys.Cur(wrongType), [new("s", A.ToString("N")), new("opt", "opt-hash")]);
        var sweeper = Sweeper();

        await sweeper.SweepAsync(CancellationToken.None);

        sweeper.Failures.Should().BeGreaterThan(0);
        sweeper.Sweeps.Should().Be(1);
        (await Db.KeyExistsAsync(ObservationKeys.Cur(Instance))).Should().BeFalse("the failing instance did not stop the pass");
    }

    private async Task OpenAndCloseAsync(Guid instanceId, Guid sessionId)
    {
        await Store.OpenAsync(instanceId, sessionId, null, "opt-hash", force: false);
        await Store.AppendAsync(instanceId, sessionId, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(instanceId, sessionId, lastAssignedQ: 1);
    }

    private async Task AgeTheCloseAsync(Guid instanceId, TimeSpan by)
    {
        var closedAt = (await Store.ReadCursorAsync(instanceId))!.ClosedAt!.Value;
        await Db.HashSetAsync(ObservationKeys.Cur(instanceId), "closedAt", (closedAt - by).ToUnixTimeMilliseconds());
    }

    private static Guid NewInstance() => Guid.NewGuid();

    private void Presence(Guid instanceId, Guid sessionId) =>
        _sessions.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new ValueTask<IReadOnlyList<WorkloadSessionInfo>>(
            new List<WorkloadSessionInfo>
            {
                new(instanceId, sessionId, "spec", new ProtocolRange("1", "1"), "1.0", null, DateTimeOffset.UnixEpoch,
                    DateTimeOffset.UnixEpoch),
            }));

    private ObservationSweeper Sweeper(WorkloadObservationReplicationOptions? options = null, bool multiReplica = true,
        RedisObservationStore? store = null)
    {
        options ??= Tuned();
        store ??= Store;
        var mode = ObservationReplicationTestMode.Create(options.Enabled ?? multiReplica, clustered: multiReplica);
        var shares = new ObservationShareProvider(ct => store.CountInstancesAsync(ct), Options.Create(options),
            _time, _probe.Metrics,
            NullLogger<ObservationShareProvider>.Instance);
        return new ObservationSweeper(mode, store, shares, _sessions, Options.Create(options), _time,
            _probe.Metrics, NullLogger<ObservationSweeper>.Instance);
    }

    private static WorkloadObservationReplicationOptions Tuned(bool enabled = true, long perStreamBudgetBytes = 8 * MiB) => new()
    {
        Enabled = enabled,
        PerStreamBudgetBytes = perStreamBudgetBytes,
        TotalBudgetBytes = 64 * MiB,
        HandoverGraceMilliseconds = 5000,
        InstanceCountCacheSeconds = 1,
        DormantAfterHours = 24,
    };

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }
}
