using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseWindowTests
{
    [Fact]
    public void A_set_that_allows_fewer_minutes_is_the_stricter_one()
    {
        var narrow = new[] { new CollapseWindow(DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(9, 0)) };
        var wide = new[]
        {
            new CollapseWindow(DayOfWeek.Monday, new TimeOnly(8, 0), new TimeOnly(17, 0)),
            new CollapseWindow(DayOfWeek.Tuesday, new TimeOnly(8, 0), new TimeOnly(17, 0)),
        };

        CollapseWindow.AllowedMinutes(narrow).Should().BeLessThan(CollapseWindow.AllowedMinutes(wide));
    }

    [Fact]
    public void A_window_that_crosses_midnight_counts_both_sides_of_it()
    {
        var overnight = new[] { new CollapseWindow(DayOfWeek.Friday, new TimeOnly(22, 0), new TimeOnly(6, 0)) };
        var evening = new[] { new CollapseWindow(DayOfWeek.Friday, new TimeOnly(18, 0), new TimeOnly(23, 0)) };

        CollapseWindow.AllowedMinutes(overnight).Should().BeGreaterThan(CollapseWindow.AllowedMinutes(evening),
            "eight hours across midnight allow more than five in the evening");
    }
}
