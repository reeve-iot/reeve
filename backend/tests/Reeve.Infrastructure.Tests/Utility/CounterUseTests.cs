using AwesomeAssertions;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class CounterUseTests
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    private static SourceReading At(double minute, double value) => new(Start.AddMinutes(minute), value);

    private static readonly Func<DateTimeOffset, DateTimeOffset> Hour = CounterUse.OnGrid(TimeSpan.FromHours(1));

    private static Dictionary<int, double> UsePerHour(SourceReading? carryIn, params SourceReading[] readings) =>
        Buckets(carryIn is { } carried ? [carried, .. readings] : readings)
            .ToDictionary(b => (int)(b.Start - Start).TotalHours, b => b.Use);

    private static List<CounterUse.Bucket> Buckets(IEnumerable<SourceReading> readings)
    {
        var accumulator = new CounterUse.Accumulator(Hour);
        foreach (var reading in readings) accumulator.Add(reading);
        return accumulator.Buckets();
    }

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
        var buckets = Buckets([At(0, 1000), At(10, 100), At(20, 10), At(30, 3), At(40, 8)]);

        buckets.Should().ContainSingle().Which.Should().Match<CounterUse.Bucket>(b => b.Use == 100 + 10 + 3 + 5 && b.Reset);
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
}
