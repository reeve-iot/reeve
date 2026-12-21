using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Clients;

public sealed class PoolBuildSpreadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);

    private static readonly PoolBuildDifference Difference = new("1.6.0+new", "1.5.0+old");

    private static readonly PoolRows Mixed = new PoolRows.Gateways([], Difference);

    private static readonly PoolRows Agreeing = new PoolRows.Gateways([]);

    private static readonly PoolBuildSpread Calm = new PoolBuildSpread.Uniform();

    private static PoolBuildSpread Since(TimeSpan age) => new PoolBuildSpread.MixedSince(Now - age, Difference);

    [Fact]
    public void Silos_that_agree_with_the_replica_are_uniform()
    {
        PoolBuildSpread.Of(Agreeing, Calm, Now).Should().Be(new PoolBuildSpread.Uniform());
    }

    [Fact]
    public void Rows_with_no_active_silo_end_a_mismatch_because_no_silo_of_another_build_is_active()
    {
        PoolBuildSpread.Of(new PoolRows.NoGateway(), Since(TimeSpan.FromMinutes(30)), Now).Should().Be(new PoolBuildSpread.Uniform());
    }

    [Fact]
    public void A_read_that_failed_or_was_not_made_keeps_the_state_and_still_ages_a_young_mismatch()
    {
        var young = Since(TimeSpan.FromMinutes(4));
        var firstSeen = Now - TimeSpan.FromMinutes(4);

        PoolBuildSpread.Of(new PoolRows.Unreadable("down"), young, Now).Should().Be(young);
        PoolBuildSpread.Of(new PoolRows.Unread(), young, Now).Should().Be(young);
        PoolBuildSpread.Of(new PoolRows.Unreadable("down"), Calm, Now).Should().Be(Calm);
        PoolBuildSpread.Of(new PoolRows.Unreadable("down"), Since(TimeSpan.FromMinutes(11)), Now)
            .Should().Be(new PoolBuildSpread.LastingMismatch(Now - TimeSpan.FromMinutes(11), Difference));
        PoolBuildSpread.Of(new PoolRows.Unreadable("down"), new PoolBuildSpread.LastingMismatch(firstSeen, Difference), Now)
            .Should().Be(new PoolBuildSpread.LastingMismatch(firstSeen, Difference));
    }

    [Fact]
    public void A_mismatch_seen_for_the_first_time_starts_the_clock_now()
    {
        PoolBuildSpread.Of(Mixed, Calm, Now).Should().Be(new PoolBuildSpread.MixedSince(Now, Difference));
    }

    [Fact]
    public void A_mismatch_younger_than_ten_minutes_keeps_the_time_it_was_first_seen()
    {
        var age = PoolBuildSpread.LastingAfter - TimeSpan.FromSeconds(1);

        PoolBuildSpread.Of(Mixed, Since(age), Now).Should().Be(new PoolBuildSpread.MixedSince(Now - age, Difference));
    }

    [Fact]
    public void A_mismatch_of_exactly_ten_minutes_is_not_yet_lasting()
    {
        PoolBuildSpread.Of(Mixed, Since(PoolBuildSpread.LastingAfter), Now).Should().BeOfType<PoolBuildSpread.MixedSince>();
    }

    [Fact]
    public void A_mismatch_older_than_ten_minutes_is_lasting_and_names_both_builds()
    {
        var age = PoolBuildSpread.LastingAfter + TimeSpan.FromSeconds(1);

        PoolBuildSpread.Of(Mixed, Since(age), Now).Should().Be(new PoolBuildSpread.LastingMismatch(Now - age, Difference));
    }

    [Fact]
    public void A_lasting_mismatch_stays_lasting_while_the_rows_still_differ()
    {
        var firstSeen = Now - TimeSpan.FromHours(3);

        PoolBuildSpread.Of(Mixed, new PoolBuildSpread.LastingMismatch(firstSeen, Difference), Now).Should().Be(new PoolBuildSpread.LastingMismatch(firstSeen, Difference));
    }

    [Fact]
    public void Agreeing_builds_end_a_lasting_mismatch_and_the_next_mismatch_starts_a_new_clock()
    {
        var lasting = new PoolBuildSpread.LastingMismatch(Now - TimeSpan.FromHours(3), Difference);

        var ended = PoolBuildSpread.Of(Agreeing, lasting, Now);
        var again = PoolBuildSpread.Of(Mixed, ended, Now + TimeSpan.FromMinutes(1));

        ended.Should().Be(new PoolBuildSpread.Uniform());
        again.Should().Be(new PoolBuildSpread.MixedSince(Now + TimeSpan.FromMinutes(1), Difference));
    }

    [Fact]
    public void A_change_of_the_other_build_is_named_and_keeps_the_time_of_the_first_sighting()
    {
        var other = new PoolBuildDifference("1.6.0+new", "1.4.0+older");

        PoolBuildSpread.Of(new PoolRows.Gateways([], other), Since(TimeSpan.FromMinutes(3)), Now)
            .Should().Be(new PoolBuildSpread.MixedSince(Now - TimeSpan.FromMinutes(3), other));
    }
}
