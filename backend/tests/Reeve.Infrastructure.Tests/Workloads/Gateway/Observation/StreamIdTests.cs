using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class StreamIdTests
{
    [Theory]
    [InlineData("1-0", "2-0")]
    [InlineData("5-1", "5-2")]
    [InlineData("9-99", "10-0")]
    [InlineData("0-0", "1726531200000-0")]
    public void Ids_order_by_milliseconds_then_sequence(string lower, string higher)
    {
        StreamId.Parse(lower).Should().BeLessThan(StreamId.Parse(higher));
        StreamId.Parse(higher).Should().BeGreaterThan(StreamId.Parse(lower));
    }

    [Fact]
    public void Ids_round_trip_through_their_text_form() =>
        StreamId.Parse(StreamId.Parse("1726531200123-7").ToString()).Should().Be(StreamId.Parse("1726531200123-7"));

    [Theory]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("a-1")]
    [InlineData("1-b")]
    [InlineData("-1-0")]
    public void Malformed_ids_are_refused(string text) =>
        StreamId.TryParse(text, out _).Should().BeFalse();

    [Theory]
    [InlineData("5-3", 9, "9-0")]
    [InlineData("5-3", 6, "6-0")]
    [InlineData("5-3", 5, "6-0")]
    [InlineData("5-3", 2, "6-0")]
    [InlineData("0-0", 1726531200000, "1726531200000-0")]
    public void A_marker_takes_a_millisecond_after_the_last_id_whatever_the_clock_says(string last, long nowMs, string next)
    {
        var marker = StreamId.Parse(last).NextMs(nowMs);

        marker.Should().Be(StreamId.Parse(next));
        marker.Should().BeGreaterThan(new StreamId(StreamId.Parse(last).Milliseconds, long.MaxValue));
    }

    [Fact]
    public void Zero_precedes_every_real_id() =>
        StreamId.Zero.Should().BeLessThan(StreamId.Parse("0-1"));
}
