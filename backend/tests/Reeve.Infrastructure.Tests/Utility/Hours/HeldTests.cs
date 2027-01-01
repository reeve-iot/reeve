using AwesomeAssertions;
using Reeve.Infrastructure.Utility.Hours;

namespace Reeve.Infrastructure.Tests.Utility.Hours;

public sealed class HeldTests
{
    private static readonly DateTimeOffset Noon = new(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_value_a_source_still_holds_lasts_until_now() =>
        new Held.Now().Until(Noon, Noon.AddHours(-3)).Should().Be(Noon);

    [Theory]
    [InlineData(-5, -3, -3)]
    [InlineData(-2, -3, -2)]
    public void A_value_nothing_holds_lasts_until_the_latest_of_the_capture_and_the_last_reading(
        int capturedHoursAgo, int readHoursAgo, int untilHoursAgo) =>
        new Held.LastHeard(Noon.AddHours(capturedHoursAgo)).Until(Noon, Noon.AddHours(readHoursAgo))
            .Should().Be(Noon.AddHours(untilHoursAgo));

    [Fact]
    public void Either_of_the_capture_and_the_last_reading_is_enough()
    {
        var earlier = Noon.AddHours(-4);

        new Held.LastHeard(earlier).Until(Noon, null).Should().Be(earlier);
        new Held.LastHeard(null).Until(Noon, earlier).Should().Be(earlier);
    }

    [Fact]
    public void A_source_never_heard_and_without_a_reading_holds_until_now() =>
        new Held.LastHeard(null).Until(Noon, null).Should().Be(Noon);
}
