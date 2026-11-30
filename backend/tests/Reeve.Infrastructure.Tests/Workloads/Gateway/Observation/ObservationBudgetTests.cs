using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationBudgetTests
{
    private const long MiB = WorkloadObservationReplicationOptions.MiB;
    private static readonly WorkloadObservationReplicationOptions Defaults = new();

    [Fact]
    public void Derived_total_leaves_room_for_every_replicas_reply_buffer()
    {
        var oneReplica = ObservationBudget.Total(Defaults, maxmemoryBytes: 256 * MiB, replicas: 1);
        var threeReplicas = ObservationBudget.Total(Defaults, maxmemoryBytes: 256 * MiB, replicas: 3);

        (oneReplica - threeReplicas).Should().Be(2 * Defaults.ReaderMaxReplyBytes);
    }

    [Fact]
    public void Derived_total_never_exceeds_the_configured_share_of_maxmemory()
    {
        var total = ObservationBudget.Total(Defaults, maxmemoryBytes: 64 * MiB, replicas: 2);
        total.Should().BeLessThanOrEqualTo(64 * MiB * Defaults.TotalBudgetPercentOfMaxmemory / 100);
    }

    [Fact]
    public void A_large_redis_is_capped_by_the_default_ceiling()
    {
        var small = ObservationBudget.Total(Defaults, maxmemoryBytes: 8L * 1024 * MiB, replicas: 2);
        var huge = ObservationBudget.Total(Defaults, maxmemoryBytes: 64L * 1024 * MiB, replicas: 2);
        huge.Should().Be(small);
    }

    [Fact]
    public void The_configured_maxmemory_drives_the_derivation_and_its_absence_means_the_ceiling()
    {
        var configured = new WorkloadObservationReplicationOptions { RedisMaxmemoryBytes = 256 * MiB };

        ObservationBudget.Total(configured, replicas: 2).Should().Be(ObservationBudget.Total(configured, 256 * MiB, replicas: 2));
        ObservationBudget.Total(configured, replicas: 2).Should().BeLessThan(ObservationBudget.DerivedTotalCeilingBytes);
        ObservationBudget.Total(Defaults, replicas: 2).Should().Be(ObservationBudget.DerivedTotalCeilingBytes);
    }

    [Fact]
    public void An_explicit_total_overrides_the_derivation()
    {
        var options = new WorkloadObservationReplicationOptions { TotalBudgetBytes = 512 * MiB };
        ObservationBudget.Total(options, maxmemoryBytes: 256 * MiB, replicas: 2).Should().Be(512 * MiB);
    }

    [Fact]
    public void Redis_without_a_limit_gets_the_default_ceiling() =>
        ObservationBudget.Total(Defaults, maxmemoryBytes: 0, replicas: 2)
            .Should().Be(ObservationBudget.Total(Defaults, maxmemoryBytes: 64L * 1024 * MiB, replicas: 0));

    [Fact]
    public void A_tiny_redis_yields_a_zero_total_rather_than_a_negative_one() =>
        ObservationBudget.Total(Defaults, maxmemoryBytes: MiB, replicas: 5).Should().Be(0);

    [Fact]
    public void Shares_across_instances_never_exceed_the_total()
    {
        foreach (var instances in new[] { 1, 2, 7, 100, 10_000 })
        {
            var share = ObservationBudget.Share(Defaults, totalBytes: 49 * MiB, instances);
            (share * instances).Should().BeLessThanOrEqualTo(49 * MiB);
            share.Should().BeLessThanOrEqualTo(Defaults.PerStreamBudgetBytes);
        }
    }

    [Fact]
    public void Batches_and_entries_are_bounded_by_fractions_of_the_share()
    {
        var share = 2 * MiB;
        ObservationBudget.BatchLimit(Defaults, share).Should().BeLessThanOrEqualTo(share / 4);
        ObservationBudget.EntryLimit(Defaults, share, snapshot: true).Should().BeLessThanOrEqualTo(share / 2);
        ObservationBudget.EntryLimit(Defaults, share, snapshot: false).Should().BeLessThanOrEqualTo(Defaults.MaxEntryBytes);
    }

    [Fact]
    public void The_maxmemory_hint_is_the_smallest_that_restores_the_minimum_share()
    {
        const int instances = 30;
        const int replicas = 2;
        var hint = ObservationBudget.MaxmemoryForMinShare(Defaults, instances, replicas);

        ShareAt(hint).Should().BeGreaterThanOrEqualTo(Defaults.MinShareBytes);
        ShareAt(hint - MiB).Should().BeLessThan(Defaults.MinShareBytes);

        long ShareAt(long maxmemory) =>
            ObservationBudget.Share(Defaults, ObservationBudget.Total(Defaults, maxmemory, replicas), instances);
    }

    [Fact]
    public void The_arithmetic_stays_positive_and_bounded_at_the_configured_maxima()
    {
        const long max = 16 * WorkloadObservationReplicationOptions.GiB;
        var options = new WorkloadObservationReplicationOptions
        {
            PerStreamBudgetBytes = max,
            TotalBudgetPercentOfMaxmemory = 1,
            ReaderMaxReplyBytes = max,
            MaxBatchBytes = max,
            MaxSnapshotBytes = max,
            MinShareBytes = max,
        };

        var hint = ObservationBudget.MaxmemoryForMinShare(options, instances: 100_000, replicas: 1_000);

        hint.Should().BeGreaterThan(ObservationBudget.TotalForMinShare(options, 100_000));
        ObservationBudget.Total(options, maxmemoryBytes: long.MaxValue, replicas: 1_000)
            .Should().BeInRange(0, ObservationBudget.DerivedTotalCeilingBytes);
        var share = ObservationBudget.Share(options, totalBytes: max, instances: 1);
        ObservationBudget.BatchLimit(options, share).Should().BePositive();
        ObservationBudget.EntryLimit(options, share, snapshot: true).Should().BePositive();
    }

    [Fact]
    public void Past_the_ceiling_the_explicit_total_hint_restores_the_minimum_share()
    {
        const int instances = 300;
        var options = new WorkloadObservationReplicationOptions
        {
            TotalBudgetBytes = ObservationBudget.TotalForMinShare(Defaults, instances),
        };

        ObservationBudget.Share(options, ObservationBudget.Total(options, 256 * MiB, replicas: 2), instances)
            .Should().BeGreaterThanOrEqualTo(Defaults.MinShareBytes);
    }

    [Fact]
    public void A_reply_count_budgets_against_what_an_entry_costs_rather_than_its_payload_alone()
    {
        var count = ObservationBudget.ReplyCount(Defaults, maxEntryBytes: 64 * 1024, instances: 1);

        (count * (64L * 1024 + 200)).Should().BeLessThanOrEqualTo(Defaults.ReaderMaxReplyBytes);
        count.Should().Be((int)(Defaults.ReaderMaxReplyBytes / (64L * 1024 + 200)));
    }

    [Fact]
    public void A_session_that_recorded_no_payload_length_still_budgets_against_a_floor()
    {
        var markersOnly = ObservationBudget.ReplyCount(Defaults, maxEntryBytes: 0, instances: 1);

        markersOnly.Should().Be((int)(Defaults.ReaderMaxReplyBytes / ObservationBudget.MinEntryCostBytes));
        markersOnly.Should().BeLessThanOrEqualTo(ObservationBudget.MaxReplyCount);
    }

    [Fact]
    public void The_reply_budget_is_split_between_the_instances_of_one_poll()
    {
        var alone = ObservationBudget.ReplyCount(Defaults, maxEntryBytes: 1024, instances: 1);
        var shared = ObservationBudget.ReplyCount(Defaults, maxEntryBytes: 1024, instances: 4);

        shared.Should().Be(alone / 4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64)]
    public void An_entry_larger_than_the_whole_reply_budget_is_still_asked_for_one_at_a_time(int instances)
    {
        ObservationBudget.ReplyCount(Defaults, maxEntryBytes: 8 * MiB, instances).Should().Be(1);
    }

    [Fact]
    public void A_reply_count_never_exceeds_its_ceiling()
    {
        var options = new WorkloadObservationReplicationOptions { ReaderMaxReplyBytes = 1024 * MiB };

        ObservationBudget.ReplyCount(options, maxEntryBytes: 0, instances: 1).Should().Be(ObservationBudget.MaxReplyCount);
    }
}
