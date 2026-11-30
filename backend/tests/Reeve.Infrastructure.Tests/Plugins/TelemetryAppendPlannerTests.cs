using System.Globalization;
using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TelemetryAppendPlannerTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly TelemetrySeriesKey Delta = new(Guid.NewGuid(), "delta");
    private static readonly TelemetrySeriesKey Power = new(Delta.DeviceSourceId, "power");
    private static readonly IReadOnlySet<(Guid, string)> DeltaIsSummed = new HashSet<(Guid, string)> { (DeviceId, Delta.MetricName) };
    private static readonly TelemetryIngestOptions Options = new();

    [Fact]
    public async Task A_single_plan_stores_every_repeated_reported_delta()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();
        var plan = await replica.PlanBatchAsync(Enumerable.Range(0, 3)
            .Select(i => Reading(Delta, 5, At.AddTicks(i))).ToArray());

        plan.Rows.Should().HaveCount(3);
        plan.Rows.Select(row => row.Sample.NumericValue).Should().NotBeEmpty().And.OnlyContain(value => value == 5d);
    }

    [Fact]
    public async Task A_single_plan_stores_every_open_closed_transition()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();
        var plan = await replica.PlanBatchAsync(new[] { 1d, 0d, 1d, 0d }
            .Select((value, i) => Reading(Power, value, At.AddTicks(i))).ToArray());

        plan.Rows.Should().HaveCount(4);
        plan.Rows.Select(row => row.Sample.NumericValue).Should().Equal([1d, 0d, 1d, 0d]);
    }

    [Fact]
    public async Task An_untimed_series_returning_to_an_earlier_value_within_the_copy_window_stores_every_reading()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();

        foreach (var value in new[] { 5d, 6d, 5d })
        {
            await replica.IngestAsync(Reading(Power, value, cluster.Now));
            cluster.Now += TimeSpan.FromSeconds(1);
        }

        cluster.Stored(Power).Should().Equal([5d, 6d, 5d], "the third reading changed the value; it is not a copy of the first");
    }

    [Theory]
    [InlineData("power")]
    [InlineData("delta")]
    public async Task Two_replicas_hearing_the_same_untimed_sequence_store_each_reading_once(string metric)
    {
        var series = metric == "power" ? Power : Delta;
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        var b = cluster.Replica();

        double[] values = [5, 6, 5];
        foreach (var value in values)
        {
            await a.IngestAsync(Reading(series, value, cluster.Now));
            await b.IngestAsync(Reading(series, value, cluster.Now.AddMilliseconds(400)));
            cluster.Now += TimeSpan.FromSeconds(1);
        }

        cluster.Stored(series).Should().Equal(values);
    }

    [Fact]
    public async Task A_replica_that_joins_the_stream_where_the_cluster_left_it_stores_nothing_again()
    {
        var cluster = new Cluster(At);
        var running = cluster.Replica();
        await running.IngestAsync(Reading(Delta, 5, cluster.Now));

        var restarted = cluster.Replica();
        cluster.Now += TimeSpan.FromSeconds(1);
        await restarted.IngestAsync(Reading(Delta, 6, cluster.Now));
        await running.IngestAsync(Reading(Delta, 6, cluster.Now.AddMilliseconds(400)));

        cluster.Stored(Delta).Should().Equal([5d, 6d]);
    }

    [Fact]
    public async Task A_replica_lagging_a_whole_burst_stores_nothing_again_once_it_has_a_predecessor_of_its_own()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        var b = cluster.Replica();
        await a.IngestAsync(Reading(Delta, 4, cluster.Now));
        await b.IngestAsync(Reading(Delta, 4, cluster.Now.AddMilliseconds(400)));

        foreach (var value in new[] { 5d, 6d })
        {
            cluster.Now += TimeSpan.FromMilliseconds(500);
            await a.IngestAsync(Reading(Delta, value, cluster.Now));
        }

        var lagging = At.AddMilliseconds(600);
        foreach (var value in new[] { 5d, 6d })
        {
            await b.IngestAsync(Reading(Delta, value, lagging));
            lagging += TimeSpan.FromMilliseconds(500);
        }

        cluster.Stored(Delta).Should().Equal([4d, 5d, 6d]);
    }

    [Fact]
    public async Task A_replica_that_joins_the_stream_behind_the_cluster_stores_its_first_reading_again()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        foreach (var value in new[] { 5d, 6d })
        {
            await a.IngestAsync(Reading(Delta, value, cluster.Now));
            cluster.Now += TimeSpan.FromMilliseconds(500);
        }

        var late = cluster.Replica();
        var lagging = At.AddMilliseconds(200);
        foreach (var value in new[] { 5d, 6d })
        {
            await late.IngestAsync(Reading(Delta, value, lagging));
            lagging += TimeSpan.FromMilliseconds(500);
        }

        cluster.Stored(Delta).Should().Equal([5d, 5d, 6d], "only the late replica's first reading was claimed anew");
    }

    [Fact]
    public async Task Equal_untimed_repeats_of_a_summed_series_within_the_copy_window_are_all_stored()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();

        foreach (var _ in Enumerable.Range(0, 3))
        {
            await replica.IngestAsync(Reading(Delta, 5, cluster.Now));
            cluster.Now += TimeSpan.FromSeconds(1);
        }

        cluster.Stored(Delta).Should().Equal([5d, 5d, 5d]);

        cluster.Now += Options.CopyDedupWindow;
        await replica.IngestAsync(Reading(Delta, 5, cluster.Now));

        cluster.Stored(Delta).Should().Equal([5d, 5d, 5d, 5d]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_summed_value_re_sent_without_being_reported_is_not_stored_again(bool timed)
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();

        await replica.IngestAsync(Reading(Delta, 5, cluster.Now, timed ? cluster.Now : null));
        foreach (var _ in Enumerable.Range(0, 3))
        {
            cluster.Now += TimeSpan.FromSeconds(60);
            await replica.IngestAsync(Reading(Delta, 5, cluster.Now, timed ? cluster.Now : null, reported: false));
        }

        cluster.Stored(Delta).Should().Equal([5d], "a heartbeat or merged state re-sending a cached delta is not consumption");
    }

    [Fact]
    public async Task A_series_suppressed_for_longer_than_its_record_lives_keeps_being_suppressed()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();
        await replica.IngestAsync(Reading(Power, 5, cluster.Now));

        for (var hour = 0; hour < 72; hour++)
        {
            cluster.Now += TimeSpan.FromHours(1);
            await replica.IngestAsync(Reading(Power, 5, cluster.Now, reported: false));
        }

        cluster.Stored(Power).Should().Equal([5d]);
    }

    [Fact]
    public async Task A_suppressed_series_is_rewritten_no_more_often_than_its_record_needs()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();
        await replica.IngestAsync(Reading(Power, 5, cluster.Now));

        for (var hour = 0; hour < 72; hour++)
        {
            cluster.Now += TimeSpan.FromHours(1);
            await replica.IngestAsync(Reading(Power, 5, cluster.Now, reported: false));
        }

        var refreshes = TimeSpan.FromHours(72) / (Cluster.RecordLifetime / 2);
        cluster.Writes(Power).Should().BeLessThanOrEqualTo((int)refreshes + 1, "one write per refresh age, plus the first reading");
    }

    [Fact]
    public async Task Equal_untimed_repeats_of_an_unsummed_series_are_one_row()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();

        foreach (var _ in Enumerable.Range(0, 3))
        {
            await replica.IngestAsync(Reading(Power, 5, cluster.Now));
            cluster.Now += TimeSpan.FromSeconds(1);
        }

        cluster.Stored(Power).Should().Equal([5d]);
    }

    [Fact]
    public async Task The_claims_of_a_batch_whose_commit_fails_are_released_so_a_replica_hearing_it_later_stores_it()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        var b = cluster.Replica();

        var failing = () => a.IngestAsync(Reading(Delta, 5, cluster.Now), commitFails: true);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        cluster.Stored(Delta).Should().BeEmpty();

        await b.IngestAsync(Reading(Delta, 5, cluster.Now.AddMilliseconds(400)));

        cluster.Stored(Delta).Should().Equal([5d], "the only replica that had claimed the reading failed to store it");
    }

    [Fact]
    public async Task A_claim_outlives_a_commit_slower_than_the_dedup_window()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        var b = cluster.Replica();

        await a.IngestAsync(Reading(Delta, 5, cluster.Now), whileCommitting: async () =>
        {
            cluster.Now += Options.CopyDedupWindow + TimeSpan.FromSeconds(1);
            await b.IngestAsync(Reading(Delta, 5, cluster.Now));
        });

        cluster.Stored(Delta).Should().Equal([5d], "the claim covers the batch, not just the dedup window");
    }

    [Fact]
    public async Task A_committed_claim_is_shortened_to_the_dedup_window()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        var b = cluster.Replica();

        await a.IngestAsync(Reading(Delta, 5, cluster.Now));
        cluster.Now += Options.CopyDedupWindow + TimeSpan.FromSeconds(1);
        await b.IngestAsync(Reading(Delta, 5, cluster.Now));

        cluster.Stored(Delta).Should().HaveCount(2,
            "past the dedup window a copy is stored again: the claim is not held for the whole commit timeout");
    }

    [Fact]
    public async Task A_slow_commit_does_not_push_the_dedup_window_past_the_next_reading()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();

        foreach (var _ in Enumerable.Range(0, 3))
        {
            await a.IngestAsync(Reading(Delta, 5, cluster.Now), whileCommitting: () =>
            {
                cluster.Now += TimeSpan.FromSeconds(1);
                return Task.CompletedTask;
            });
            cluster.Now += TimeSpan.FromSeconds(2.5);
        }

        cluster.Stored(Delta).Should().HaveCount(3, "each reading arrived more than the dedup window after the previous one");
    }

    [Fact]
    public async Task A_failed_commit_does_not_move_the_last_stored_value()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();
        await replica.IngestAsync(Reading(Power, 5, cluster.Now));
        cluster.Now += TimeSpan.FromSeconds(10);

        var failing = () => replica.IngestAsync(Reading(Power, 6, cluster.Now), commitFails: true);
        await failing.Should().ThrowAsync<InvalidOperationException>();
        cluster.Now += TimeSpan.FromSeconds(10);
        await replica.IngestAsync(Reading(Power, 5, cluster.Now));

        cluster.Stored(Power).Should().Equal([5d], "the 6 was never stored, so a later 5 repeats the stored value");
    }

    [Fact]
    public async Task An_equal_reading_observed_before_the_latest_stored_one_is_appended_without_becoming_the_latest()
    {
        var cluster = new Cluster(At);
        var replica = cluster.Replica();

        await replica.IngestAsync(Reading(Power, 5, cluster.Now, observedAt: At.AddSeconds(10)));
        await replica.IngestAsync(Reading(Power, 5, cluster.Now, observedAt: At.AddSeconds(5)));
        await replica.IngestAsync(Reading(Power, 5, cluster.Now, observedAt: At.AddSeconds(11)));

        cluster.StoredTimes(Power).Should().Equal([At.AddSeconds(5), At.AddSeconds(10)],
            "a late reading is back-filled, and the series' latest stays the later one");
    }

    [Fact]
    public async Task Timed_readings_never_take_a_claim_and_every_replica_derives_the_same_rows()
    {
        var cluster = new Cluster(At);
        var a = cluster.Replica();
        var b = cluster.Replica();

        foreach (var (value, seconds) in new[] { (5d, 1), (6d, 2), (5d, 3), (5d, 4) })
        {
            await a.IngestAsync(Reading(Delta, value, cluster.Now, observedAt: At.AddSeconds(seconds)));
            await b.IngestAsync(Reading(Delta, value, cluster.Now.AddMilliseconds(400), observedAt: At.AddSeconds(seconds)));
        }

        cluster.ClaimRequests.Should().Be(0);
        cluster.Stored(Delta).Should().Equal([5d, 6d, 5d, 5d]);
    }

    private static TelemetryReading Reading(
        TelemetrySeriesKey series, double value, DateTimeOffset capturedAt, DateTimeOffset? observedAt = null, bool reported = true) =>
        new(series, DeviceId, TelemetryValueKind.Number, value.ToString("R", CultureInfo.InvariantCulture), value, null, null, null,
            capturedAt, observedAt, reported);

    private sealed class Cluster(DateTimeOffset now)
    {
        private readonly Dictionary<TelemetryCopyKey, (object Owner, DateTimeOffset Expires)> claims = [];
        private readonly Dictionary<TelemetrySeriesKey, (TelemetryLastValue Value, DateTimeOffset Expires)> lastValues = [];

        public static readonly TimeSpan RecordLifetime = TimeSpan.FromDays(1);
        private readonly Dictionary<(DateTimeOffset At, Guid Id), (TelemetrySeriesKey Series, double Value)> rows = [];

        public DateTimeOffset Now { get; set; } = now;

        public int ClaimRequests { get; private set; }

        private readonly Dictionary<TelemetrySeriesKey, int> writes = [];

        public int Writes(TelemetrySeriesKey series) => writes.TryGetValue(series, out var count) ? count : 0;

        public Node Replica() => new(this);

        public IReadOnlyList<double> Stored(TelemetrySeriesKey series) =>
            rows.Where(r => r.Value.Series == series).OrderBy(r => r.Key.At).Select(r => r.Value.Value).ToArray();

        public IReadOnlyList<DateTimeOffset> StoredTimes(TelemetrySeriesKey series) =>
            rows.Where(r => r.Value.Series == series).Select(r => r.Key.At).Order().ToArray();

        public sealed class Node(Cluster cluster) : ITelemetryLastValueStore
        {
            private readonly TelemetryStreamPredecessors predecessors = new();

            public bool ClaimsCopies => true;

            public Task<TelemetryAppendPlan> PlanBatchAsync(IReadOnlyList<TelemetryReading> readings) =>
                TelemetryAppendPlanner.PlanAsync(readings, this, predecessors, DeltaIsSummed, Options, CancellationToken.None);

            public async Task IngestAsync(TelemetryReading reading, bool commitFails = false, Func<Task>? whileCommitting = null)
            {
                var plan = await TelemetryAppendPlanner.PlanAsync([reading], this, predecessors, DeltaIsSummed, Options, CancellationToken.None);
                await TelemetryAppendPlanner.CommitAsync(plan, this, Options, async () =>
                {
                    if (whileCommitting is not null)
                    {
                        await whileCommitting();
                    }

                    if (commitFails)
                    {
                        throw new InvalidOperationException("The database refused the batch.");
                    }

                    foreach (var row in plan.Rows)
                    {
                        cluster.rows.TryAdd((row.Sample.RecordedAtUtc, row.Sample.Id), (row.Reading.Series, row.Sample.NumericValue!.Value));
                    }
                });
            }

            public TimeSpan? RecordRefreshAge => RecordLifetime / 2;

            public Task<IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue>> ReadAsync(
                IReadOnlyCollection<TelemetrySeriesKey> series, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyDictionary<TelemetrySeriesKey, TelemetryLastValue>>(
                    cluster.lastValues
                        .Where(kv => series.Contains(kv.Key) && kv.Value.Expires > cluster.Now)
                        .ToDictionary(kv => kv.Key, kv => kv.Value.Value));

            public Task<IReadOnlySet<TelemetryCopyKey>> ClaimAsync(
                IReadOnlyCollection<TelemetryCopyKey> copies, TimeSpan window, CancellationToken cancellationToken)
            {
                cluster.ClaimRequests++;
                var won = new HashSet<TelemetryCopyKey>();
                foreach (var copy in copies)
                {
                    if (cluster.claims.TryGetValue(copy, out var held) && held.Expires > cluster.Now)
                    {
                        if (ReferenceEquals(held.Owner, this))
                        {
                            cluster.claims[copy] = (this, cluster.Now + window);
                            won.Add(copy);
                        }

                        continue;
                    }

                    cluster.claims[copy] = (this, cluster.Now + window);
                    won.Add(copy);
                }

                return Task.FromResult<IReadOnlySet<TelemetryCopyKey>>(won);
            }

            public Task SettleAsync(IReadOnlyCollection<TelemetryCopyKey> settled, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken)
            {
                foreach (var claim in settled)
                {
                    if (cluster.claims.TryGetValue(claim, out var held) && ReferenceEquals(held.Owner, this))
                    {
                        cluster.claims[claim] = (held.Owner, expiresAtUtc);
                    }
                }

                return Task.CompletedTask;
            }

            public Task ReleaseAsync(IReadOnlyCollection<TelemetryCopyKey> released, CancellationToken cancellationToken)
            {
                foreach (var claim in released)
                {
                    if (cluster.claims.TryGetValue(claim, out var held) && ReferenceEquals(held.Owner, this))
                    {
                        cluster.claims.Remove(claim);
                    }
                }

                return Task.CompletedTask;
            }

            public Task AdvanceAsync(IReadOnlyCollection<TelemetryAdvance> advances, CancellationToken cancellationToken)
            {
                foreach (var advance in advances)
                {
                    if (!cluster.lastValues.TryGetValue(advance.Series, out var current)
                        || current.Value.RecordedAtUtc <= advance.Next.RecordedAtUtc)
                    {
                        cluster.lastValues[advance.Series] = (advance.Next, cluster.Now + RecordLifetime);
                        cluster.writes[advance.Series] = cluster.Writes(advance.Series) + 1;
                    }
                }

                return Task.CompletedTask;
            }
        }
    }
}
