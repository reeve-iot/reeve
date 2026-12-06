using AwesomeAssertions;
using Reeve.Infrastructure.Automations.Triggers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public class PlateListTests
{
    [Theory]
    [InlineData("wx12345", "WX12345")]
    [InlineData("WX 12345", "WX12345")]
    [InlineData("WX-12345", "WX12345")]
    [InlineData("  wx - 123 45  ", "WX12345")]
    [InlineData("WX12345", "WX12345")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void Normalise_uppercases_and_strips_spaces_and_hyphens(string? input, string expected)
        => PlateList.Normalise(input).Should().Be(expected);

    [Fact]
    public void Parses_one_plate_per_line()
        => PlateList.Parse("WX12345\nGD98765\nPO11111")
            .Should().BeEquivalentTo(["WX12345", "GD98765", "PO11111"]);

    [Fact]
    public void Ignores_blank_lines_and_surrounding_whitespace()
        => PlateList.Parse("\n  WX 12345  \n\n\t\n GD-98765\n\n")
            .Should().BeEquivalentTo(["WX12345", "GD98765"]);

    [Fact]
    public void Reads_windows_line_endings()
        => PlateList.Parse("WX12345\r\nGD98765\r\n")
            .Should().BeEquivalentTo(["WX12345", "GD98765"]);

    [Fact]
    public void Collapses_entries_that_differ_only_in_case_spacing_or_hyphens()
        => PlateList.Parse("WX12345\nwx 12345\nWX-12345\nGD98765")
            .Should().BeEquivalentTo(["WX12345", "GD98765"],
                because: "the same plate typed three ways is one watched plate, not three");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n \n\t")]
    public void An_empty_configuration_is_an_empty_list(string? configured)
        => PlateList.Parse(configured).Should().BeEmpty();

    [Theory]
    [InlineData("inList", PlateMatchMode.InList)]
    [InlineData("notInList", PlateMatchMode.NotInList)]
    [InlineData("NOTINLIST", PlateMatchMode.NotInList)]
    [InlineData("  any  ", PlateMatchMode.Any)]
    public void Reads_the_three_match_modes(string configured, PlateMatchMode expected)
    {
        PlateList.TryParseMode(configured, out var mode).Should().BeTrue();
        mode.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("whatever-the-frontend-sent")]
    public void An_unrecognised_match_mode_reads_as_the_narrowest_one(string? configured)
    {
        PlateList.TryParseMode(configured, out var mode).Should().BeFalse();
        mode.Should().Be(PlateMatchMode.InList,
            because: "a typo must not silently widen a gate automation from 'these plates' to 'any plate'");
    }

    [Theory]
    [InlineData("inList")]
    [InlineData("  notInList  ")]
    [InlineData("ANY")]
    public void A_mode_the_operator_can_actually_have_meant_is_reported_as_read(string configured)
        => PlateList.TryParseMode(configured, out _).Should().BeTrue();

    [Theory]
    [InlineData("in-list")]
    [InlineData("anyy")]
    [InlineData("notinthelist")]
    public void A_mode_that_is_none_of_the_three_is_reported_as_unread(string configured)
    {
        var read = PlateList.TryParseMode(configured, out var mode);

        read.Should().BeFalse(
            because: "the narrow fallback is safe but silent, and the caller is the only place that can say so");
        mode.Should().Be(PlateMatchMode.InList);
    }
}
