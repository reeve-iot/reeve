using AwesomeAssertions;

namespace Reeve.Infrastructure.Tests.PlanComparison;

[Collection(ProcessGcStateCollection.Name)]
public sealed class HotPathComparisonTests
{
    private static HotPathMeasurement Measured(double median, double noise, long bytes, long maxBytes) =>
        new("m", median, median, noise, bytes, maxBytes);

    [Fact]
    public void A_difference_inside_the_noise_is_not_a_regression()
    {
        var comparison = new HotPathComparison(Measured(1000, 200, 64, 64), Measured(1150, 100, 64, 64));

        comparison.Regressions.Should().BeEmpty();
    }

    [Fact]
    public void A_difference_beyond_the_noise_is_slower()
    {
        var comparison = new HotPathComparison(Measured(1000, 100, 64, 64), Measured(1500, 200, 64, 64));

        comparison.Regressions.Should().ContainSingle().Which.Should().StartWith("slower");
    }

    [Fact]
    public void An_allocation_above_every_old_round_is_flagged_and_one_within_them_is_not()
    {
        new HotPathComparison(Measured(1000, 100, 64, 80), Measured(1000, 100, 72, 90)).Regressions.Should().BeEmpty();
        new HotPathComparison(Measured(1000, 100, 64, 80), Measured(1000, 100, 96, 96)).Regressions
            .Should().ContainSingle().Which.Should().StartWith("allocates more");
    }

    [Fact]
    public void Compare_measures_the_allocations_of_the_two_paths()
    {
        object? sink = null;

        var comparison = HotPath.Compare(
            "lean", () => sink = null, "allocating", () => sink = new byte[512], callsPerRound: 200, rounds: 5);

        GC.KeepAlive(sink);
        comparison.Old.MedianAllocatedBytes.Should().BeLessThan(32);
        comparison.New.MedianAllocatedBytes.Should().BeGreaterThanOrEqualTo(512);
        comparison.Regressions.Should().Contain(r => r.StartsWith("allocates more"));
    }

    [Fact]
    public async Task CompareAsync_counts_what_a_continuation_allocates_on_another_thread()
    {
        object? sink = null;

        var comparison = await HotPath.CompareAsync(
            "lean", () => Task.CompletedTask,
            "allocating", async () => { await Task.Yield(); sink = new byte[512]; },
            callsPerRound: 200, rounds: 5);

        GC.KeepAlive(sink);
        comparison.New.MedianAllocatedBytes.Should().BeGreaterThanOrEqualTo(512);
        comparison.Regressions.Should().Contain(r => r.StartsWith("allocates more"));
    }
}
