using AwesomeAssertions;
using Reeve.Mobile.Core.BabyMonitor;

namespace Reeve.Mobile.Tests;

public sealed class AlarmVolumeTests
{
    private static readonly double[] SevenStep = [double.NegativeInfinity, -40, -31, -23, -15, -7, 0];

    private static double? Curve(int index) => SevenStep[index];

    private static double ToDb(double gain) => 20 * Math.Log10(gain);

    private static double TargetDb(int percent, int max = 6) => TargetDbOf(percent, max, Curve);

    private static double TargetDbOf(int percent, int max, Func<int, double?> curve)
    {
        var at = AlarmVolume.Normalize(percent) / 100.0 * max;
        var lo = (int)Math.Floor(at);
        var hi = (int)Math.Ceiling(at);
        return curve(lo)!.Value + ((at - lo) * (curve(hi)!.Value - curve(lo)!.Value));
    }

    [Theory]
    [InlineData(37)]
    [InlineData(50)]
    [InlineData(70)]
    [InlineData(90)]
    public void A_level_sounds_equally_loud_whatever_the_stream_above_it(int percent)
    {
        var target = (int)Math.Ceiling(AlarmVolume.Normalize(percent) / 100.0 * 6);
        for (var stream = target; stream <= 6; stream++)
        {
            var gain = AlarmVolume.Gain(percent, stream, 6, 1, Curve);

            (SevenStep[stream] + ToDb(gain)).Should().BeApproximately(TargetDb(percent), 0.01, $"stream {stream}");
        }
    }

    [Fact]
    public void A_higher_level_never_plays_quieter_on_the_same_stream()
    {
        var previous = 0.0;
        for (var percent = AlarmVolume.MinPercent; percent <= AlarmVolume.MaxPercent; percent++)
        {
            var gain = AlarmVolume.Gain(percent, 6, 6, 1, Curve);

            gain.Should().BeGreaterThanOrEqualTo(previous, $"level {percent}");
            previous = gain;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_ring_is_never_louder_than_the_stream(bool nonMonotoneCurve)
    {
        double[] table = nonMonotoneCurve ? [double.NegativeInfinity, -10, -40, -5, -30, -2, -20] : SevenStep;
        for (var percent = 0; percent <= 120; percent += 5)
        {
            for (var stream = 0; stream <= 6; stream++)
            {
                var gain = AlarmVolume.Gain(percent, stream, 6, 1, index => table[index]);

                gain.Should().BeInRange(0, 1);
                (gain > 0).Should().Be(percent > 0, $"level {percent}");
            }
        }
    }

    [Theory]
    [InlineData(15, 20)]
    [InlineData(25, 8)]
    [InlineData(100, 7)]
    [InlineData(50, 6)]
    public void A_stream_exactly_at_the_target_is_at_the_level_and_one_step_below_it_is_not(int percent, int max)
    {
        var exact = percent * max / 100;

        AlarmVolume.Reach(percent, exact, max, 1).Should().Be(AlarmVolumeReach.AtLevel);
        AlarmVolume.Reach(percent, exact - 1, max, 1).Should().NotBe(AlarmVolumeReach.AtLevel);
    }

    [Fact]
    public void A_stream_below_the_target_plays_at_the_streams_volume()
    {
        AlarmVolume.Reach(80, 2, 6, 1).Should().Be(AlarmVolumeReach.BelowLevel);
        AlarmVolume.Gain(80, 2, 6, 1, Curve).Should().Be(1);
    }

    private static double LoudnessDb(int percent, int stream, int max, int lowest, double[] table)
        => table[stream] + ToDb(AlarmVolume.Gain(percent, stream, max, lowest, index => table[index]));

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(10)]
    public void A_level_below_the_lowest_step_sounds_quieter_than_it_by_the_amplitude_ratio(int percent)
    {
        var lowestPercent = 100.0 * 1 / 6;

        var loudness = LoudnessDb(percent, 6, 6, 1, SevenStep);

        loudness.Should().BeApproximately(SevenStep[1] + (20 * Math.Log10(percent / lowestPercent)), 0.01);
        loudness.Should().BeLessThan(SevenStep[1]);
    }

    [Fact]
    public void Levels_below_the_lowest_step_rise_strictly_and_join_the_curve_without_a_jump()
    {
        var below = new[] { 1, 5, 10, 16 }.Select(percent => LoudnessDb(percent, 6, 6, 1, SevenStep)).ToArray();
        var atLowest = LoudnessDb(100 / 6 + 1, 6, 6, 1, SevenStep);

        below.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        below.Last().Should().BeLessThan(SevenStep[1]);
        (SevenStep[1] - below.Last()).Should().BeLessThan(0.5);
        (atLowest - SevenStep[1]).Should().BeInRange(0, 1);
    }

    [Fact]
    public void Levels_at_or_above_the_lowest_step_follow_the_streams_curve_as_before()
    {
        LoudnessDb(50, 6, 6, 1, SevenStep).Should().BeApproximately(SevenStep[3], 0.01);
        LoudnessDb(100, 6, 6, 1, SevenStep).Should().BeApproximately(SevenStep[6], 0.01);

        var table = new[] { double.NegativeInfinity, -60, -50, -40, -35, -30, -26, -22, -18, -15, -12, -9, -6, -3, -1, 0 };
        LoudnessDb(20, 15, 15, 3, table).Should().BeApproximately(table[3], 0.01);
    }

    [Fact]
    public void The_extension_starts_from_the_lowest_step_whichever_it_is()
    {
        double[] table = [double.NegativeInfinity, -60, -50, -40, -35, -30, -26, -22, -18, -15, -12, -9, -6, -3, -1, 0];
        const int lowest = 3;
        var lowestPercent = 100.0 * lowest / 15;

        var loudness = LoudnessDb(10, 15, 15, lowest, table);

        loudness.Should().BeApproximately(table[lowest] + (20 * Math.Log10(10 / lowestPercent)), 0.01);
    }

    [Fact]
    public void A_stream_lower_than_the_target_still_caps_a_level_below_the_lowest_step()
    {
        AlarmVolume.Gain(50, 2, 6, 1, Curve).Should().Be(1);
        AlarmVolume.Gain(80, 3, 6, 1, Curve).Should().Be(1);
        AlarmVolume.Gain(2, 1, 6, 1, Curve).Should().BeLessThan(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(25)]
    [InlineData(50)]
    [InlineData(99)]
    public void On_a_one_step_stream_every_level_is_below_the_floor_and_plays_at_that_share_of_the_amplitude(int percent)
    {
        double[] table = [double.NegativeInfinity, 0];

        var gain = AlarmVolume.Gain(percent, 1, 1, 1, index => table[index]);

        gain.Should().BeApproximately(percent / 100.0, 1e-9);
        AlarmVolume.Gain(100, 1, 1, 1, index => table[index]).Should().BeApproximately(1, 1e-9);
    }

    [Fact]
    public void A_low_level_sounds_equally_loud_whatever_the_stream_above_the_lowest_step()
    {
        var reference = LoudnessDb(5, 1, 6, 1, SevenStep);

        for (var stream = 2; stream <= 6; stream++)
        {
            LoudnessDb(5, stream, 6, 1, SevenStep).Should().BeApproximately(reference, 0.01, $"stream {stream}");
        }
    }

    [Fact]
    public void A_stream_below_the_lowest_step_is_below_the_level_however_low_the_level()
    {
        AlarmVolume.Reach(10, 1, 100, 2).Should().Be(AlarmVolumeReach.BelowLevel);
    }

    [Fact]
    public void A_stream_below_the_lowest_step_is_below_the_level_even_when_the_ratio_would_pass()
    {
        AlarmVolume.Reach(10, 2, 15, 3).Should().Be(AlarmVolumeReach.BelowLevel);
        AlarmVolume.Reach(10, 3, 15, 3).Should().Be(AlarmVolumeReach.AtLevel);
    }

    [Fact]
    public void Each_curve_index_is_read_once_per_gain()
    {
        var reads = new List<int>();

        AlarmVolume.Gain(50, 6, 6, 1, index =>
        {
            reads.Add(index);
            return SevenStep[index];
        });

        reads.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_curve_that_answers_once_and_then_fails_still_gives_a_sound_gain()
    {
        var calls = 0;

        var gain = AlarmVolume.Gain(50, 6, 6, 1, index => ++calls > 1 ? null : SevenStep[index]);

        gain.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    [InlineData(int.MinValue)]
    public void A_level_of_zero_or_below_is_muted_and_plays_no_sound(int stored)
    {
        AlarmVolume.Normalize(stored).Should().Be(0);
        AlarmVolume.IsMuted(stored).Should().BeTrue();
        AlarmVolume.Gain(stored, 6, 6, 1, Curve).Should().Be(0);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(37)]
    [InlineData(100)]
    public void A_level_above_zero_is_not_muted_and_a_typed_level_is_kept_as_typed(int stored)
    {
        AlarmVolume.IsMuted(stored).Should().BeFalse();
        AlarmVolume.Normalize(stored).Should().Be(stored);
        AlarmVolume.Gain(stored, 6, 6, 1, Curve).Should().BeGreaterThan(0);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(5000)]
    [InlineData(int.MaxValue)]
    public void A_stored_level_above_the_range_lands_on_the_loudest_level(int stored)
    {
        AlarmVolume.Normalize(stored).Should().Be(100);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(25, 25)]
    [InlineData(26, 30)]
    [InlineData(41, 100)]
    [InlineData(-3, 0)]
    public void A_slider_position_maps_to_its_percent_and_a_position_off_the_track_is_clamped(int position, int percent)
    {
        AlarmVolume.PercentAt(position).Should().Be(percent);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(25, 25)]
    [InlineData(27, 25)]
    [InlineData(28, 26)]
    [InlineData(101, 40)]
    [InlineData(-5, 0)]
    public void A_percent_maps_to_the_nearest_slider_position_and_one_off_the_range_is_clamped(int percent, int position)
    {
        AlarmVolume.PositionOf(percent).Should().Be(position);
    }

    [Fact]
    public void The_slider_has_forty_one_positions_that_rise_strictly_and_each_comes_back_to_itself()
    {
        var positions = Enumerable.Range(0, AlarmVolume.MaxPosition + 1).ToArray();
        var percents = positions.Select(AlarmVolume.PercentAt).ToArray();

        positions.Should().HaveCount(41);
        percents.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        percents.First().Should().Be(AlarmVolume.MinPercent);
        percents.Last().Should().Be(AlarmVolume.MaxPercent);
        positions.Select(position => AlarmVolume.PositionOf(AlarmVolume.PercentAt(position))).Should().Equal(positions);
    }

    [Fact]
    public void The_position_of_a_percent_is_never_further_from_it_than_any_other_position()
    {
        for (var percent = AlarmVolume.MinPercent; percent <= AlarmVolume.MaxPercent; percent++)
        {
            var chosen = Math.Abs(AlarmVolume.PercentAt(AlarmVolume.PositionOf(percent)) - percent);
            var best = Enumerable.Range(0, AlarmVolume.MaxPosition + 1).Min(position => Math.Abs(AlarmVolume.PercentAt(position) - percent));

            chosen.Should().Be(best, $"percent {percent}");
        }
    }

    public static IEnumerable<object[]> UnreadableCurves()
    {
        yield return [(Func<int, double?>)(_ => null)];
        yield return [(Func<int, double?>)(_ => double.NaN)];
        yield return [(Func<int, double?>)(index => index == 3 ? double.NegativeInfinity : -10.0 * (7 - index))];
        yield return [(Func<int, double?>)(index => index == 6 ? null : -10.0 * (7 - index))];
    }

    [Theory]
    [MemberData(nameof(UnreadableCurves))]
    public void An_unreadable_curve_falls_back_to_a_sound_gain(Func<int, double?> curve)
    {
        for (var percent = 1; percent <= AlarmVolume.MaxPercent; percent += 3)
        {
            for (var stream = 1; stream <= 6; stream++)
            {
                var gain = AlarmVolume.Gain(percent, stream, 6, 1, curve);

                double.IsFinite(gain).Should().BeTrue();
                gain.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(1);
            }
        }
    }

    [Fact]
    public void The_fallback_curve_keeps_a_level_equally_loud_across_the_streams_above_it()
    {
        Func<int, double?> unreadable = _ => null;
        const int percent = 50;
        var reference = double.NaN;
        for (var stream = 3; stream <= 6; stream++)
        {
            var gain = AlarmVolume.Gain(percent, stream, 6, 1, unreadable);
            var loudness = (-50 * (1 - (stream / 6.0))) + ToDb(gain);
            reference = double.IsNaN(reference) ? loudness : reference;

            loudness.Should().BeApproximately(reference, 0.01);
        }
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(-1, 6)]
    [InlineData(3, 0)]
    public void A_zero_stream_or_a_zero_maximum_is_silent(int stream, int max)
    {
        AlarmVolume.Reach(50, stream, max, 1).Should().Be(AlarmVolumeReach.Silent);
    }

    [Fact]
    public void The_reached_percentage_follows_the_stream_and_a_zero_maximum_reads_as_zero()
    {
        AlarmVolume.ReachedPercent(3, 6).Should().Be(50);
        AlarmVolume.ReachedPercent(9, 6).Should().Be(100);
        AlarmVolume.ReachedPercent(3, 0).Should().Be(0);
    }
}
