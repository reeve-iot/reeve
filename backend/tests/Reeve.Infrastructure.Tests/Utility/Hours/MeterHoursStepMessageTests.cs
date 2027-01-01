using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class MeterHoursStepMessageTests
{
    [Fact]
    public void A_meter_closed_ahead_of_the_clock_is_named_with_both_times_and_the_remedy()
    {
        var meter = Guid.NewGuid();
        var book = new MeterBook.Current(
            new MeterSource(meter, Guid.NewGuid(), "value", "kWh", MeasurementKind.CumulativeCounter),
            new DateTimeOffset(2030, 1, 2, 3, 0, 0, TimeSpan.Zero),
            Last: null);

        var message = MeterHoursStep.ClosedAhead(book, new DateTimeOffset(2026, 3, 10, 12, 30, 0, TimeSpan.Zero)).Message;

        message.Should().Contain(meter.ToString())
            .And.Contain("2030-01-02 03:00:00Z")
            .And.Contain("2026-03-10 12:30:00Z")
            .And.Contain("save it with another unit")
            .And.Contain("become estimates");
    }
}
