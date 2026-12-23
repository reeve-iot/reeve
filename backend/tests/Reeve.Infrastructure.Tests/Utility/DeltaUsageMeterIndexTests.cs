using System.Collections.Frozen;
using AwesomeAssertions;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class DeltaUsageMeterIndexTests
{
    [Fact]
    public void The_series_are_the_loaded_ones_and_none_before_the_first_load()
    {
        var meters = new SettableConfigView<UtilityMeterState>();
        var index = new DeltaUsageMeterIndex(meters);
        index.Series.Should().BeEmpty();
        var series = (Guid.NewGuid(), "sensor.energy");

        meters.Set(new UtilityMeterState(new[] { series }.ToFrozenSet()));

        index.Series.Should().Equal(series);
    }
}
