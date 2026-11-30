using AwesomeAssertions;
using Reeve.Application.Utility;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class CounterUseTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    private static SamplePoint At(double minute, double value) => new(Start.AddMinutes(minute), value);

    private static readonly Func<DateTimeOffset, DateTimeOffset> Hour = CounterUse.OnGrid(TimeSpan.FromHours(1));

    private static Dictionary<int, double> UsePerHour(SamplePoint? carryIn, params SamplePoint[] readings) =>
        CounterUse.PerBucket(carryIn, readings, Hour).ToDictionary(b => (int)(b.Start - Start).TotalHours, b => b.Use);

    [Fact]
    public void A_reset_inside_a_bucket_counts_the_new_reading_as_use_in_that_bucket()
    {
        var use = UsePerHour(At(-10, 600), At(10, 610), At(20, 5), At(30, 12));

        use.Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 10 + 5 + 7 });
    }

    [Fact]
    public void A_reset_that_opens_a_bucket_belongs_to_that_bucket_and_not_to_the_one_before()
    {
        var use = UsePerHour(null, At(10, 600), At(50, 610), At(65, 4), At(70, 9));

        use.Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 10, [1] = 4 + 5 });
    }

    [Fact]
    public void The_carry_in_is_the_baseline_of_the_first_step_and_is_not_use_itself()
    {
        UsePerHour(At(-30, 100), At(10, 130)).Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 30 });
        UsePerHour(null, At(10, 130)).Should().BeEmpty();
    }

    [Fact]
    public void A_silence_is_counted_on_the_bucket_of_the_reading_that_ends_it()
    {
        var use = UsePerHour(null, At(10, 100), At(185, 160));

        use.Should().BeEquivalentTo(new Dictionary<int, double> { [3] = 60 });
    }

    [Fact]
    public void A_fall_to_exactly_half_is_a_dip_and_to_just_under_half_is_a_reset()
    {
        CounterUse.Step(1000, 500).Should().Be((0, false));
        CounterUse.Step(1000, 499.9).Should().Be((499.9, true));
        CounterUse.Step(1000, 900).Should().Be((0, false));
    }

    [Fact]
    public void A_dip_becomes_the_baseline_for_the_next_step()
    {
        UsePerHour(null, At(0, 1000), At(10, 900), At(20, 950)).Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 50 });
    }

    [Fact]
    public void Several_resets_in_a_row_each_count_their_own_new_reading()
    {
        var buckets = CounterUse.PerBucket(null, [At(0, 1000), At(10, 100), At(20, 10), At(30, 3), At(40, 8)], Hour);

        buckets.Should().ContainSingle().Which.Should().Match<CounterUse.Bucket>(b => b.Use == 100 + 10 + 3 + 5 && b.Reset);
    }

    [Fact]
    public void The_total_is_the_sum_of_the_buckets_for_the_same_readings()
    {
        SamplePoint[] readings = [At(10, 610), At(70, 5), At(190, 40), At(300, 100), At(360, 95)];
        var carry = At(-30, 600);

        var buckets = CounterUse.PerBucket(carry, readings, Hour);
        var (use, reset) = CounterUse.Total([carry, .. readings]);

        use.Should().BeApproximately(buckets.Sum(b => b.Use), 1e-9);
        reset.Should().BeTrue();
    }

    [Fact]
    public void A_negative_reading_counts_no_use_and_is_not_a_baseline()
    {
        UsePerHour(null, At(0, 100), At(10, -50), At(20, 130)).Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 30 });
        UsePerHour(At(-10, -300), At(10, 100), At(20, 120)).Should().BeEquivalentTo(new Dictionary<int, double> { [0] = 20 });
    }

    [Fact]
    public void Use_is_unknown_until_two_readings_make_a_step_and_a_negative_reading_does_not_make_one()
    {
        var accumulator = new CounterUse.Accumulator(Hour);

        accumulator.Add(At(0, 100));
        accumulator.Measured.Should().BeFalse();
        accumulator.Add(At(10, -5));
        accumulator.Measured.Should().BeFalse();
        accumulator.Add(At(20, 100));
        accumulator.Measured.Should().BeTrue();
    }

    [Fact]
    public void A_reading_exactly_at_a_bucket_start_closes_the_previous_bucket()
    {
        var use = UsePerHour(At(-30, 100), At(0, 130), At(30, 140), At(60, 170), At(90, 175));

        use.Should().BeEquivalentTo(new Dictionary<int, double> { [-1] = 30, [0] = 10 + 30, [1] = 5 });
    }

    [Fact]
    public void A_reading_at_the_window_end_is_included_and_one_at_the_window_start_is_only_the_baseline()
    {
        var from = Start;
        var to = Start.AddHours(1);
        SamplePoint[] stored = [At(-20, 100), At(0, 110), At(30, 125), At(60, 150), At(90, 400)];

        var samples = SampleSlicingHelper.SliceCounter(stored, from, to);
        var (use, _) = CounterUse.Total(samples);

        samples.Select(s => s.NumericValue).Should().Equal(110, 125, 150);
        use.Should().Be(40);
    }

    [Fact]
    public void Adjacent_windows_count_a_boundary_reading_once()
    {
        SamplePoint[] stored = [At(0, 100), At(60, 130), At(120, 190)];
        var first = CounterUse.Total(SampleSlicingHelper.SliceCounter(stored, Start, Start.AddHours(1))).Use;
        var second = CounterUse.Total(SampleSlicingHelper.SliceCounter(stored, Start.AddHours(1), Start.AddHours(2))).Use;
        var whole = CounterUse.Total(SampleSlicingHelper.SliceCounter(stored, Start, Start.AddHours(2))).Use;

        (first, second).Should().Be((30, 60));
        (first + second).Should().Be(whole);
    }

    [Fact]
    public void Buckets_taken_from_a_list_of_starts_close_on_their_end()
    {
        DateTimeOffset[] starts = [Start, Start.AddHours(2), Start.AddHours(5)];
        var bucketOf = CounterUse.AmongStarts(starts);

        bucketOf(Start.AddMinutes(1)).Should().Be(Start);
        bucketOf(Start.AddHours(2)).Should().Be(Start);
        bucketOf(Start.AddHours(2).AddTicks(1)).Should().Be(Start.AddHours(2));
        bucketOf(Start.AddHours(8)).Should().Be(Start.AddHours(5));
    }

    [Fact]
    public void Readings_tied_on_a_boundary_count_their_step_once_across_adjacent_windows()
    {
        SamplePoint[] stored = [At(0, 100), At(60, 130), At(60, 140), At(120, 190)];
        var first = CounterUse.Total(SampleSlicingHelper.SliceCounter(stored, Start, Start.AddHours(1))).Use;
        var second = CounterUse.Total(SampleSlicingHelper.SliceCounter(stored, Start.AddHours(1), Start.AddHours(2))).Use;
        var whole = CounterUse.Total(SampleSlicingHelper.SliceCounter(stored, Start, Start.AddHours(2))).Use;

        (first, second).Should().Be((40, 50));
        (first + second).Should().Be(whole);
    }
}
