using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Household;

namespace Reeve.Mobile.Tests;

public sealed class HomeElectricityLayoutTests
{
    private static readonly Dictionary<char, double> Watts = new()
    {
        ['M'] = 10, ['W'] = 2, ['G'] = 5, ['F'] = 3, ['C'] = 4, ['S'] = 6, ['P'] = 2,
    };

    private static Guid Id(char device) => new($"00000000-0000-0000-0000-0000000000{(int)device:x2}");

    private static TypedDeviceSummaryResponse Device(char name, bool unreachable) =>
        new(
            Id(name), $"src-{name}", name.ToString(), "outlet", unreachable ? "offline" : "online", null, null, null, null, null, null, null, "fresh", true,
            new(Id(name), true, true, "role", null, false, true),
            [],
            CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?> { ["sensor.power"] = new(CapabilityKind.Number, Number: Watts[name]) },
            AvailabilityDescriptor: new(DeviceType.Outlet, [new CapabilityAvailability("sensor.power", CapabilityKind.Number, Controllable: false, "Power", Unit: "watt")]));

    [Theory]
    [InlineData("A garage", "MWGF", "M", "", 10)]
    [InlineData("A2 silent main", "MWGF", "W", "M", 2)]
    [InlineData("B forgotten parent", "MWGF", "FGMW", "", 20)]
    [InlineData("C only the washing machine", "WFG", "FGW", "", 10)]
    [InlineData("D whole-home meter and loose plugs", "MWF", "FMW", "", 15)]
    [InlineData("E garage with a sub-meter", "MWGCF", "GM", "", 15)]
    [InlineData("E2 silent garage", "MWGCF", "CM", "G", 14)]
    [InlineData("H three levels", "MSPF", "M", "", 10)]
    [InlineData("H2 silent main", "MSPF", "S", "M", 6)]
    [InlineData("H3 two silent levels", "MSPF", "FMPS", "MS", 5)]
    [InlineData("I excluded main", "MWF", "FMW", "", 15)]
    [InlineData("J hidden main", "WGF", "FGW", "", 10)]
    [InlineData("K no meters", "WF", "FW", "", 5)]
    public void Power_now_isTheSumOfTheReadingsTheServerLists(string home, string present, string readings, string unreachable, double watts)
    {
        var devices = present.Select(name => Device(name, unreachable.Contains(name))).ToList();
        var draw = new HomeElectricityCount(
            HomeElectricityBasis.AllDevices, [.. readings.Select(name => new CountedReading(Id(name), name.ToString(), "sensor.power"))], [], []);

        var stats = HomeSummary.From(devices, draw);

        stats.Single(stat => stat.Kind == HomeStatKind.Power).Value.Should().Be(CanonicalValueFormatter.Number(watts, "watt"), home);
    }

    [Theory]
    [InlineData("a forgotten parent meter", "MWGF", "MWGF", HomeElectricityBasis.AllDevices, 20, "approximate")]
    [InlineData("only the washing machine metered", "WFG", "WFG", HomeElectricityBasis.AllDevices, 10, "approximate")]
    [InlineData("a marked whole-home meter and free sockets", "MWF", "M", HomeElectricityBasis.MainMeters, 10, "")]
    [InlineData("a marked house and a marked garage", "MWGF", "MG", HomeElectricityBasis.MainMeters, 15, "")]
    [InlineData("a silent marked meter", "MWF", "W", HomeElectricityBasis.SubMeters, 2, "incomplete")]
    public void Power_now_saysWhatTheServerCounted(string home, string present, string readings, string basis, double watts, string note)
    {
        var devices = present.Select(name => Device(name, unreachable: false)).ToList();
        var draw = new HomeElectricityCount(
            basis, [.. readings.Select(name => new CountedReading(Id(name), name.ToString(), "sensor.power"))], [], []);

        var power = HomeSummary.From(devices, draw).Single(stat => stat.Kind == HomeStatKind.Power);

        var value = CanonicalValueFormatter.Number(watts, "watt");
        power.Value.Should().Be(value, home);
        power.Label.Should().Be("Power now", home);
        power.Note.Should().Be(note, home);
        power.AccessibleDescription.Should().Be(note.Length == 0 ? $"Power now, {value}" : $"Power now, {note}, {value}", home);
    }
}
