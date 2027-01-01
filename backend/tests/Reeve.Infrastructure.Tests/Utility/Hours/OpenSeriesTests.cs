using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class OpenSeriesTests
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(null, -48)]
    [InlineData(-60, -48)]
    [InlineData(-2, -2)]
    public void A_series_is_read_from_its_last_reading_but_no_further_back_than_two_days_before_the_closed_hour(
        int? lastHoursAgo, int fromHoursAgo)
    {
        var book = Book(Guid.NewGuid(), lastHoursAgo is { } ago ? new SourceReading(Noon.AddHours(ago), 1) : null);

        new OpenSeries([book], (_, _) => { }).Bounds.Values.Should().Equal(Noon.AddHours(fromHoursAgo));
    }

    [Fact]
    public void A_series_two_meters_share_is_read_from_the_earlier_of_their_bounds()
    {
        var device = Guid.NewGuid();

        var series = new OpenSeries(
            [Book(device, new SourceReading(Noon.AddHours(-2), 1)), Book(device, new SourceReading(Noon.AddHours(-7), 1))],
            (_, _) => { });

        series.Bounds.Values.Should().Equal(Noon.AddHours(-7));
    }

    [Fact]
    public void Every_meter_gets_the_readings_of_its_own_series_and_a_silent_one_gets_none()
    {
        var shared = Guid.NewGuid();
        MeterBook.Current[] books = [Book(shared), Book(shared), Book(Guid.NewGuid()), Book(Guid.NewGuid())];
        var seen = new Dictionary<Guid, double[]>();
        var series = new OpenSeries(
            books, (book, readings) => seen.Add(book.Source.MeterId, [.. readings.Select(reading => reading.Value)]));

        series.Add((shared, "value"), new SourceReading(Noon, 1));
        series.Add((shared, "value"), new SourceReading(Noon.AddMinutes(1), 2));
        series.Add((books[2].Source.DeviceId, "value"), new SourceReading(Noon, 3));
        series.Complete();

        seen.Should().BeEquivalentTo(new Dictionary<Guid, double[]>
        {
            [books[0].Source.MeterId] = [1, 2],
            [books[1].Source.MeterId] = [1, 2],
            [books[2].Source.MeterId] = [3],
            [books[3].Source.MeterId] = [],
        });
    }

    private static MeterBook.Current Book(Guid device, SourceReading? last = null) =>
        new(new MeterSource(Guid.NewGuid(), device, "value", "kWh", MeasurementKind.CumulativeCounter), Noon, last);
}
