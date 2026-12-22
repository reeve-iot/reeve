using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Clock;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Triggers;

public sealed class SunTriggerOffsetTests
{
    [Theory]
    [InlineData("""{"event":"Sunset","offsetMinutes":-15}""", -15)]
    [InlineData("""{"event":"Sunset","offsetMinutes":"-15"}""", -15)]
    [InlineData("""{"event":"Sunrise","offsetMinutes":30}""", 30)]
    [InlineData("""{"event":"Sunrise"}""", 0)]
    public void Reads_the_stored_offset_whether_it_is_a_number_or_numeric_text(string configurationJson, int expected) =>
        ClockSchedule.OffsetMinutesOf(TriggerConfiguration.Parse(configurationJson)).Should().Be(expected);
}
