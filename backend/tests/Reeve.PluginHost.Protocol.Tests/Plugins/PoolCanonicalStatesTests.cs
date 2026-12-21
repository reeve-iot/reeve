using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

public sealed class PoolCanonicalStatesTests
{
    private static readonly Guid Id = Guid.Parse("6f1d8a52-3c4e-4b7a-9d21-0a5e7c3b9f10");
    private static readonly DateTimeOffset Updated = new(2026, 12, 2, 8, 30, 0, TimeSpan.Zero);

    private static readonly IReadOnlyList<CanonicalUnmappedProperty> Unmapped =
        [new CanonicalUnmappedProperty("vendor.extra", UnmappedPropertyValueType.String, "value", "Extra", null, true)];

    public static TheoryData<DeviceType> CanonicalTypes =>
        new(Samples().Keys.OrderBy(type => type));

    [Theory]
    [MemberData(nameof(CanonicalTypes))]
    public void Every_canonical_subtype_round_trips_with_its_reported_keys(DeviceType type)
    {
        var original = Samples()[type] with { ReportedKeys = new HashSet<string> { "a", "b" } };

        var read = PoolCanonicalStates.FromWire(PoolCanonicalStates.ToWire(original));

        read.Should().BeOfType(original.GetType());
        read.Should().BeEquivalentTo(original, options => options.ComparingRecordsByMembers());
        read.ReportedKeys.Should().BeEquivalentTo(["a", "b"]);
        read.UnmappedProperties.Should().ContainSingle().Which.Key.Should().Be("vendor.extra");
    }

    [Fact]
    public void Every_canonical_device_type_but_unknown_is_covered()
    {
        Samples().Keys.Should().BeEquivalentTo(Enum.GetValues<DeviceType>().Where(type => type != DeviceType.Unknown));
    }

    [Fact]
    public void Null_reported_keys_stay_null()
    {
        var original = Samples()[DeviceType.Switch];

        var wire = PoolCanonicalStates.ToWire(original);
        var read = PoolCanonicalStates.FromWire(wire);

        wire.ReportedKeys.Should().BeNull();
        read.ReportedKeys.Should().BeNull();
    }

    [Fact]
    public void A_device_type_without_a_canonical_record_is_refused()
    {
        using var document = System.Text.Json.JsonDocument.Parse("{}");
        var wire = new PoolCanonicalState(DeviceType.Unknown, document.RootElement.Clone(), null);

        var act = () => PoolCanonicalStates.FromWire(wire);

        act.Should().Throw<PoolCallException>().Which.Code.Should().Be(PluginCallCodes.ValueNotCarried);
    }

    private static Dictionary<DeviceType, CanonicalDevice> Samples()
    {
        SwitchDevice Switch() => new(Id, "s", "n", true, Updated, [new SwitchChannel(1, true, "one")], UnmappedProperties: Unmapped);
        return new CanonicalDevice[]
        {
            Switch(),
            new LightDevice(Id, "s", "n", true, Updated, true, 50, 3000, new ColorValue(1, 2, 3), "rainbow", Unmapped),
            new OutletDevice(Id, "s", "n", true, Updated, [new OutletChannel(1, true)], UnmappedProperties: Unmapped),
            new SensorDevice(Id, "s", "n", true, Updated, Temperature: 21.5, UnmappedProperties: Unmapped),
            new ClimateDevice(Id, "s", "n", true, Updated, CurrentTemperature: 20.5, UnmappedProperties: Unmapped),
            new CoverDevice(Id, "s", "n", true, Updated, 40, UnmappedProperties: Unmapped),
            new LockDevice(Id, "s", "n", true, Updated, "locked", UnmappedProperties: Unmapped),
            new FanDevice(Id, "s", "n", true, Updated, true, UnmappedProperties: Unmapped),
            new SmokeCoDetectorDevice(Id, "s", "n", true, Updated, SmokeDetected: true, UnmappedProperties: Unmapped),
            new GasDetectorDevice(Id, "s", "n", true, Updated, GasDetected: true, UnmappedProperties: Unmapped),
            new ValveDevice(Id, "s", "n", true, Updated, true, UnmappedProperties: Unmapped),
            new CoordinatorDevice(Id, "s", "n", true, Updated, FirmwareVersion: "1.2", UnmappedProperties: Unmapped),
            new SirenDevice(Id, "s", "n", true, Updated, true, UnmappedProperties: Unmapped),
            new HumidifierDevice(Id, "s", "n", true, Updated, true, UnmappedProperties: Unmapped),
            new WaterHeaterDevice(Id, "s", "n", true, Updated, true, UnmappedProperties: Unmapped),
            new VacuumDevice(Id, "s", "n", true, Updated, UnmappedProperties: Unmapped) { SelectedAreas = ["kitchen"] },
            new MediaPlayerDevice(Id, "s", "n", true, Updated, UnmappedProperties: Unmapped),
            new AlarmControlPanelDevice(Id, "s", "n", true, Updated, "disarmed", UnmappedProperties: Unmapped),
            new CameraDevice(Id, "s", "n", true, Updated, UnmappedProperties: Unmapped),
            new ChimeDevice(Id, "s", "n", true, Updated, Sound: "ding", Enabled: true, UnmappedProperties: Unmapped),
            new ApplianceDevice(Id, "s", "n", true, Updated, DeviceClass: "dishwasher", OperationalState: "paused", RemainingTime: 600, UnmappedProperties: Unmapped),
            new AirPurifierDevice(Id, "s", "n", true, Updated, IsOn: true, FanMode: "auto", Percent: 40, Pm25: 12.5, AirQuality: "fair", HepaFilterLife: 80, HepaFilterChange: "ok", UnmappedProperties: Unmapped),
            new EvChargerDevice(Id, "s", "n", true, Updated, State: "plugged_in_charging", ChargingEnabled: true, MaximumChargeCurrent: 16, Power: 7400, StateOfCharge: 55, UnmappedProperties: Unmapped),
            new SceneControllerDevice(Id, "s", "n", true, Updated, Unmapped, Buttons: [new ButtonChannel(1, "top")]),
        }.ToDictionary(device => device.Type);
    }
}
