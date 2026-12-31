using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class HomeElectricityTests
{
    private static readonly Dictionary<char, double> Watts = new()
    {
        ['M'] = 10, ['W'] = 2, ['G'] = 5, ['F'] = 3, ['C'] = 4, ['S'] = 6, ['P'] = 2,
    };

    private static Guid Id(char device) => new($"00000000-0000-0000-0000-0000000000{(int)device:x2}");

    private static List<HomeElectricity.Meter> Meters(string layout)
    {
        var specs = layout.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var ids = specs.ToDictionary(spec => spec[0], _ => Guid.NewGuid());
        return specs
            .Select(spec => new HomeElectricity.Meter(
                ids[spec[0]],
                spec.Length > 2 && spec[1] == '>' ? ids[spec[2]] : null,
                !spec.EndsWith('x'),
                spec.EndsWith('*'),
                Id(spec[0]),
                "sensor.energy",
                DateTimeOffset.UnixEpoch))
            .ToList();
    }

    private static List<HomeElectricity.Device> Devices(string visible) =>
        visible.Select(d => new HomeElectricity.Device(Id(d), d.ToString(), ["sensor.power"])).ToList();

    private static string Names(IEnumerable<NamedDevice> devices) => string.Concat(devices.Select(d => d.DeviceName).Order());

    [Theory]
    [InlineData("A garage", "M* W>M G", "MWGF", "", HomeElectricityBasis.MainMeters, "M", "", "", 10)]
    [InlineData("A garage marked too", "M* W>M G*", "MWGF", "", HomeElectricityBasis.MainMeters, "GM", "", "", 15)]
    [InlineData("A2 silent main", "M* W>M G", "MWGF", "M", HomeElectricityBasis.SubMeters, "W", "M", "", 2)]
    [InlineData("B forgotten parent", "M W G", "MWGF", "", HomeElectricityBasis.AllDevices, "FGMW", "", "GMW", 20)]
    [InlineData("C only the washing machine", "W", "WFG", "", HomeElectricityBasis.AllDevices, "FGW", "", "W", 10)]
    [InlineData("D whole-home meter and loose plugs", "M", "MWF", "", HomeElectricityBasis.AllDevices, "FMW", "", "M", 15)]
    [InlineData("E garage with a sub-meter", "M* W>M G* C>G", "MWGCF", "", HomeElectricityBasis.MainMeters, "GM", "", "", 15)]
    [InlineData("E2 silent garage", "M* W>M G* C>G", "MWGCF", "G", HomeElectricityBasis.SubMeters, "CM", "G", "", 14)]
    [InlineData("H three levels", "M* S>M P>S", "MSPF", "", HomeElectricityBasis.MainMeters, "M", "", "", 10)]
    [InlineData("H2 silent main", "M* S>M P>S", "MSPF", "M", HomeElectricityBasis.SubMeters, "S", "M", "", 6)]
    [InlineData("H3 two silent levels", "M* S>M P>S", "MSPF", "MS", HomeElectricityBasis.SubMeters, "P", "M", "", 2)]
    [InlineData("H4 silent main beside a loose plug", "M* W>M G", "MWGF", "MW", HomeElectricityBasis.AllDevices, "FGMW", "M", "", 8)]
    [InlineData("I excluded main", "Mx W>M", "MWF", "", HomeElectricityBasis.AllDevices, "FMW", "", "", 15)]
    [InlineData("J hidden main", "M* W>M G", "WGF", "", HomeElectricityBasis.AllDevices, "FGW", "", "G", 10)]
    [InlineData("K no meters", "", "WF", "", HomeElectricityBasis.AllDevices, "FW", "", "", 5)]
    public void Count_SaysWhatEntersTheHomeAndOnWhichBasis(
        string home, string meters, string visible, string silent, string basis, string counted, string silentMains, string lone, double watts)
    {
        var reporting = visible.Except(silent).Select(Id).ToHashSet();

        var result = HomeElectricity.Count(Meters(meters), Devices(visible), reporting);

        result.Basis.Should().Be(basis, home);
        string.Concat(result.Readings.Select(r => r.DeviceName).Order()).Should().Be(counted, home);
        Names(result.SilentMains).Should().Be(silentMains, home);
        Names(result.LoneMeters).Should().Be(lone, home);
        result.Readings.Where(r => reporting.Contains(r.DeviceId)).Sum(r => Watts[r.DeviceName[0]]).Should().Be(watts, home);
    }

    [Fact]
    public void Count_ASingleMeteredDeviceAddedUp_IsStillAdvisedToMarkIt()
    {
        var result = HomeElectricity.Count(Meters("W"), Devices("W"), new HashSet<Guid> { Id('W') });

        Names(result.LoneMeters).Should().Be("W");
    }

    [Theory]
    [InlineData("sensor.energy,outlet.power.energy", "sensor.energy")]
    [InlineData("outlet.power.energy", "outlet.power.energy")]
    public void Count_OnAMainMetersDevice_CountsOnlyTheReadingTheMeterReadsWhenTheDeviceHasIt(string declared, string counted)
    {
        var mains = new HomeElectricity.Device(Id('M'), "M", declared.Split(','));

        var result = HomeElectricity.Count(Meters("M* W>M"), [mains], new HashSet<Guid> { Id('M') });

        result.Readings.Select(r => r.Property).Should().Equal(counted);
    }

    [Theory]
    [InlineData("evcharger.sessionEnergy,evcharger.energy", "evcharger.energy")]
    [InlineData("evcharger.sessionEnergy", "evcharger.sessionEnergy")]
    public void Count_AChargerIsCountedOnce(string declared, string counted)
    {
        var charger = new HomeElectricity.Device(Id('C'), "C", declared.Split(','));

        var result = HomeElectricity.Count([], [charger], new HashSet<Guid> { Id('C') });

        result.Readings.Select(r => r.Property).Should().Equal(counted);
    }
}
