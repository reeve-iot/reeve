using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class TelemetryLastValuesTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);
    private static readonly TelemetrySeriesKey Power = new(Guid.NewGuid(), "power");
    private static readonly TelemetrySeriesKey OtherSource = new(Guid.NewGuid(), "power");

    private readonly TelemetryLastValues lastValues = new();

    [Fact]
    public void The_values_survive_consecutive_state_versions()
    {
        Store(Power, stateVersion: 7);

        lastValues.Observe(Power.DeviceSourceId, 8);
        lastValues.Observe(Power.DeviceSourceId, 9);

        lastValues.Read([Power]).Should().ContainKey(Power);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(1)]
    public void A_state_version_that_does_not_follow_the_last_one_drops_the_values_of_that_source_only(long stateVersion)
    {
        Store(Power, stateVersion: 7);
        Store(OtherSource, stateVersion: 7);

        lastValues.Observe(Power.DeviceSourceId, stateVersion);

        lastValues.Read([Power, OtherSource]).Keys.Should().Equal([OtherSource]);
    }

    [Fact]
    public void A_forgotten_source_has_no_values()
    {
        Store(Power, stateVersion: 1);
        Store(OtherSource, stateVersion: 1);

        lastValues.Forget([Power.DeviceSourceId]);

        lastValues.Read([Power, OtherSource]).Keys.Should().Equal([OtherSource]);
    }

    private void Store(TelemetrySeriesKey series, long stateVersion)
    {
        lastValues.Observe(series.DeviceSourceId, stateVersion);
        lastValues.Advance(new Dictionary<TelemetrySeriesKey, TelemetryLastValue> { [series] = new("n:5", At) });
    }
}
