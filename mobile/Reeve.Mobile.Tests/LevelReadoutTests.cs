using System.Globalization;
using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class LevelReadoutTests
{
    private static NumberControlRow Row(double min, double max, string? unit, double value, bool reported = true) =>
        new("light.brightness", "Brightness", isControllable: true, min, max, step: null, unit, value, send: null, reported);

    [Fact]
    public void A_wide_domain_reads_in_whole_numbers_with_its_unit()
    {
        LevelReadout.Describe(0.404, Row(0, 100, "percent", 40)).Should().Be(CanonicalValueFormatter.Number(40, "percent"));
    }

    [Fact]
    public void A_narrow_domain_keeps_one_decimal()
    {
        LevelReadout.Describe(0.55, Row(0, 5, null, 2)).Should().Be(2.8.ToString("0.#", CultureInfo.CurrentCulture));
    }

    [Fact]
    public void The_level_is_read_on_the_domain_the_device_declares()
    {
        LevelReadout.Describe(0.5, Row(100, 300, null, 100)).Should().Be("200");
    }

    [Fact]
    public void A_level_the_device_has_not_reported_reads_as_missing()
    {
        LevelReadout.Describe(0, Row(0, 100, "percent", 0, reported: false)).Should().Be(CanonicalValueFormatter.Missing);
    }

    [Fact]
    public void A_level_the_user_picks_before_any_report_is_shown()
    {
        LevelReadout.Describe(0.3, Row(0, 100, null, 0, reported: false)).Should().Be("30");
    }

    [Fact]
    public void No_number_row_reads_as_nothing()
    {
        LevelReadout.Describe(0.5, null).Should().BeEmpty();
    }
}
