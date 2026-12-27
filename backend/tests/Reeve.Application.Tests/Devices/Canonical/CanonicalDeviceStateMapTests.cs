using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Reeve.Application.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Domain.Entities;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Devices.Canonical;

public sealed class CanonicalDeviceStateMapTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-06-04T10:00:00Z");

    private static CanonicalDeviceState StateOf(CanonicalContracts.CanonicalDevice device) =>
        CanonicalDeviceStateReader.From(device);

    [Fact]
    public void Light_colorTemperature_is_the_kelvin_value_not_a_mired_number()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-1", "Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: false, Brightness: null , ColorTemperature: 4000);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light,
            ("light.isOn", CapabilityKind.Toggle),
            ("light.brightness", CapabilityKind.Number),
            ("light.colorTemperature", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map.Should().ContainKey("light.colorTemperature");
        map["light.colorTemperature"].Should().NotBeNull();
        map["light.colorTemperature"]!.Kind.Should().Be(CapabilityKind.Number);
        map["light.colorTemperature"]!.Number.Should().Be(4000, "the value is canonical kelvin, never the vendor mired");
    }

    [Fact]
    public void SceneController_battery_is_projected_even_though_its_buttons_are_stateless()
    {
        var remote = new CanonicalContracts.SceneControllerDevice(
            Guid.NewGuid(), "2245995111443796323:0", "IKEA remote", Online: true, LastUpdateUtc: Now,
            UnmappedProperties: null, BatteryLevel: 100, BatteryLow: false);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.SceneController,
            ("scenecontroller.batteryLevel", CapabilityKind.Number),
            ("scenecontroller.batteryLow", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(remote), descriptor);

        map["scenecontroller.batteryLevel"].Should().NotBeNull();
        map["scenecontroller.batteryLevel"]!.Kind.Should().Be(CapabilityKind.Number);
        map["scenecontroller.batteryLevel"]!.Number.Should().Be(100);
        map["scenecontroller.batteryLow"].Should().NotBeNull();
        map["scenecontroller.batteryLow"]!.Toggle.Should().BeFalse();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(null)]
    public void SceneController_projects_the_dial_last_used_once_there_is_one(int? dial)
    {
        var remote = new CanonicalContracts.SceneControllerDevice(
            Guid.NewGuid(), "remote-1", "Wheel", Online: true, LastUpdateUtc: Now,
            UnmappedProperties: null, BatteryLevel: null, BatteryLow: null)
        {
            LastUsedDial = dial,
        };
        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.SceneController, ("scenecontroller.lastUsedDial", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(remote), descriptor);

        map["scenecontroller.lastUsedDial"]?.Number.Should().Be(dial);
        (map["scenecontroller.lastUsedDial"] is null).Should().Be(dial is null);
    }

    [Fact]
    public void Light_brightness_key_is_present_but_its_value_is_null_while_off()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-2", "Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: false, Brightness: null, ColorTemperature: 4000);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light,
            ("light.brightness", CapabilityKind.Number),
            ("light.colorTemperature", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map.Should().ContainKey("light.brightness", "presence is declared by the descriptor regardless of value");
        map["light.brightness"].Should().BeNull("brightness has no current value while the light is off");
    }

    [Fact]
    public void Light_brightness_carries_the_canonical_percent_value_when_on()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-3", "Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: true, Brightness: 65 , ColorTemperature: 3000);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light, ("light.brightness", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map["light.brightness"]!.Number.Should().Be(65, "brightness is canonical percent");
    }

    [Fact]
    public void Light_color_is_surfaced_as_the_canonical_rgb_value()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-4", "RGB Lamp", Online: true, LastUpdateUtc: Now,
            IsOn: true, Brightness: 100,
            Color: new CanonicalContracts.ColorValue(Red: 10, Green: 20, Blue: 30));

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light, ("light.color", CapabilityKind.Color));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map["light.color"].Should().NotBeNull();
        map["light.color"]!.Kind.Should().Be(CapabilityKind.Color);
        map["light.color"]!.Color.Should().NotBeNull();
        map["light.color"]!.Color!.Red.Should().Be(10);
        map["light.color"]!.Color!.Green.Should().Be(20);
        map["light.color"]!.Color!.Blue.Should().Be(30);
    }

    [Fact]
    public void Lock_lockState_is_the_canonical_token()
    {
        var lockDevice = new CanonicalContracts.LockDevice(
            Guid.NewGuid(), "lock-1", "Front door", Online: true, LastUpdateUtc: Now,
            LockState: CanonicalContracts.LockStateTokens.Locked, BatteryLevel: 90);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Lock,
            ("lock.lockState", CapabilityKind.Enum),
            ("lock.batteryLevel", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(lockDevice), descriptor);

        map["lock.lockState"].Should().NotBeNull();
        map["lock.lockState"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["lock.lockState"]!.Text.Should().Be("locked", "the canonical token, never the vendor LOCK/UNLOCK");
        map["lock.batteryLevel"]!.Number.Should().Be(90);
    }

    [Fact]
    public void Channel_list_key_is_present_with_a_null_value_and_expands_into_per_gang_toggles()
    {
        var outlet = new CanonicalContracts.OutletDevice(
            Guid.NewGuid(), "outlet-1", "Plug", Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.OutletChannel(0, IsOn: true, Label: "Plug") },
            Power: new CanonicalContracts.PowerSpec(Power: 12.5));

        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Outlet,
        [
            new CapabilityAvailability("outlet.channels", CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new ChannelDeclaration(0, "plug", "Plug")],
            },
            new CapabilityAvailability("outlet.power.power", CapabilityKind.Number, false, "Power"),
        ]);

        var map = CanonicalDeviceStateMap.Build(StateOf(outlet), descriptor);

        map.Keys.Should().BeEquivalentTo(new[] { "outlet.channels", "outlet.channels[0].isOn", "outlet.power.power" },
            "the descriptor's channel-list capability expands into a list key plus one positional key per gang");
        map["outlet.channels"].Should().BeNull("the channel-list kind carries no scalar value of its own");
        map["outlet.power.power"]!.Number.Should().Be(12.5);
    }

    [Fact]
    public void Multi_gang_switch_surfaces_each_gang_on_off_under_its_canonical_index()
    {
        var sw = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-1", "Hallway", Online: true, LastUpdateUtc: Now,
            Channels: new[]
            {
                new CanonicalContracts.SwitchChannel(0, IsOn: true, Label: "Left"),
                new CanonicalContracts.SwitchChannel(1, IsOn: false, Label: "Right"),
            });

        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(0, "left", "Left"), new ChannelDeclaration(1, "right", "Right")],
        }]);

        var map = CanonicalDeviceStateMap.Build(StateOf(sw), descriptor);

        map["switch.channels[0].isOn"].Should().NotBeNull();
        map["switch.channels[0].isOn"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["switch.channels[0].isOn"]!.Toggle.Should().Be(true, "gang at index 0 is on");

        map["switch.channels[1].isOn"].Should().NotBeNull();
        map["switch.channels[1].isOn"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["switch.channels[1].isOn"]!.Toggle.Should().Be(false, "gang at index 1 is off");
    }

    [Fact]
    public void Channel_key_uses_the_gangs_canonical_index_not_its_array_position()
    {
        var sw = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-2", "Sparse", Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(2, IsOn: true) });

        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(2, "sparse", "Sparse")],
        }]);

        var map = CanonicalDeviceStateMap.Build(StateOf(sw), descriptor);

        map.Should().ContainKey("switch.channels[2].isOn", "the bracket index is the gang's canonical Index");
        map.Should().NotContainKey("switch.channels[0].isOn", "the array position must not be used as the key");
        map["switch.channels[2].isOn"]!.Toggle.Should().Be(true);
    }

    [Fact]
    public void State_channel_absent_from_the_descriptor_is_not_projected()
    {
        var sw = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-3", "Switch", Online: true, LastUpdateUtc: Now,
            Channels: [new CanonicalContracts.SwitchChannel(4, true), new CanonicalContracts.SwitchChannel(99, false)]);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Switch,
        [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
        {
            Channels = [new ChannelDeclaration(4, "stable-4", "Declared")],
        }]);

        var map = CanonicalDeviceStateMap.Build(StateOf(sw), descriptor);

        map.Should().ContainKey("switch.channels[4].isOn");
        map.Should().NotContainKey("switch.channels[99].isOn");
    }

    [Fact]
    public void Missing_descriptor_does_not_project_state_only_channels()
    {
        var sw = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-3", "Catalog", Online: true, LastUpdateUtc: Now,
            Channels: new[] { new CanonicalContracts.SwitchChannel(0, IsOn: false) });

        var map = CanonicalDeviceStateMap.Build(StateOf(sw), descriptor: null);

        map.Should().NotContainKey("switch.channels[0].isOn");
    }

    [Fact]
    public void Without_a_descriptor_the_type_level_catalog_drives_the_key_set()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-1", "Probe", Online: true, LastUpdateUtc: Now,
            Temperature: 21.5, Humidity: null);

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor: null);

        var catalogKeys = CanonicalCapabilityCatalog.All[DeviceType.Sensor].Select(d => d.Key);
        map.Keys.Should().BeEquivalentTo(catalogKeys, "the catalog defines the key set when no descriptor is present");
        map["sensor.temperature"]!.Number.Should().Be(21.5);
        map["sensor.humidity"].Should().BeNull("humidity is absent on this instance");
    }

    [Fact]
    public void A_descriptor_with_no_capabilities_projects_an_empty_map()
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "sensor-2", "Probe", Online: true, LastUpdateUtc: Now, Temperature: 19.0);

        var emptyDescriptor = new CapabilityAvailabilityDescriptor(DeviceType.Sensor, Array.Empty<CapabilityAvailability>());
        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), emptyDescriptor);

        map.Should().BeEmpty("a descriptor with no capabilities projects no values");
    }

    [Theory]
    [InlineData("sensor.co2",             1200d)]
    [InlineData("sensor.voc",             45.5d)]
    [InlineData("sensor.pm1",             8.3d)]
    [InlineData("sensor.pm25",            15.7d)]
    [InlineData("sensor.pm10",            22.1d)]
    [InlineData("sensor.formaldehyde",    0.08d)]
    [InlineData("sensor.airQualityIndex", 3d)]
    [InlineData("sensor.soilMoisture",    60d)]
    [InlineData("sensor.noise",           42d)]
    [InlineData("sensor.uvIndex",         7d)]
    [InlineData("sensor.power",           100.5d)]
    [InlineData("sensor.energy",          500d)]
    [InlineData("sensor.voltage",         230d)]
    [InlineData("sensor.current",         2.5d)]
    [InlineData("sensor.flow",            1.5d)]
    [InlineData("sensor.carbonMonoxide",  4d)]
    [InlineData("sensor.nitrogenDioxide", 21d)]
    [InlineData("sensor.ozone",           60d)]
    [InlineData("sensor.radon",           110d)]
    [InlineData("sensor.energyPrice",     -0.0125d)]
    public void Number_Resolver_FieldSet_ResolvesNumberWithCorrectValue(string key, double value)
    {
        var sensor = BuildSensorWithField(key, value);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Sensor,
            (key, CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        var entry = map[key];
        entry.Should().NotBeNull($"{key} = {value} must yield a non-null canonical value");
        entry!.Kind.Should().Be(CapabilityKind.Number, $"{key} is a numeric capability → kind Number");
        entry.Number.Should().Be(value, $"{key} must carry the value {value} set on SensorDevice");
    }

    [Theory]
    [InlineData("sensor.co2")]
    [InlineData("sensor.voc")]
    [InlineData("sensor.pm1")]
    [InlineData("sensor.pm25")]
    [InlineData("sensor.pm10")]
    [InlineData("sensor.formaldehyde")]
    [InlineData("sensor.airQualityIndex")]
    [InlineData("sensor.soilMoisture")]
    [InlineData("sensor.noise")]
    [InlineData("sensor.uvIndex")]
    [InlineData("sensor.power")]
    [InlineData("sensor.energy")]
    [InlineData("sensor.voltage")]
    [InlineData("sensor.current")]
    [InlineData("sensor.flow")]
    [InlineData("sensor.carbonMonoxide")]
    [InlineData("sensor.nitrogenDioxide")]
    [InlineData("sensor.ozone")]
    [InlineData("sensor.radon")]
    [InlineData("sensor.energyPrice")]
    public void Number_Resolver_FieldNull_KeyPresentWithNullValue(string key)
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "hap-number-null", "Null Number Sensor", Online: true, LastUpdateUtc: Now);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Sensor,
            (key, CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor);

        map.Should().ContainKey(key,
            $"the descriptor declares {key} so the key must be emitted even when the field is null");
        map[key].Should().BeNull(
            $"a null {key.Split('.')[1]} field has no current value → the map entry value is null");
    }

    [Theory]
    [InlineData("sensor.occupancyDetected", "OccupancyDetected")]
    [InlineData("sensor.presenceDetected",  "PresenceDetected")]
    [InlineData("sensor.leakDetected",      "LeakDetected")]
    [InlineData("sensor.rainDetected",      "RainDetected")]
    [InlineData("sensor.freezeDetected",    "FreezeDetected")]
    [InlineData("sensor.vibrationDetected", "VibrationDetected")]
    [InlineData("sensor.tamperDetected",    "TamperDetected")]
    [InlineData("sensor.gasDetected",       "GasDetected")]
    [InlineData("sensor.contactOpen",       "ContactOpen")]
    public void Toggle_Resolver_FieldSetTrue_ResolvesToggleTrue(string key, string fieldName)
    {
        var sensor = BuildSensorWithBoolField(fieldName, value: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Sensor,
            (key, CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        var entry = map[key];
        entry.Should().NotBeNull($"{key} = true must yield a non-null canonical value");
        entry!.Kind.Should().Be(CapabilityKind.Toggle, $"{key} is a binary capability → kind Toggle");
        entry.Toggle.Should().Be(true, $"{key} with field=true must carry boolean true");
    }

    [Theory]
    [InlineData("sensor.occupancyDetected", "OccupancyDetected")]
    [InlineData("sensor.presenceDetected",  "PresenceDetected")]
    [InlineData("sensor.leakDetected",      "LeakDetected")]
    [InlineData("sensor.rainDetected",      "RainDetected")]
    [InlineData("sensor.freezeDetected",    "FreezeDetected")]
    [InlineData("sensor.vibrationDetected", "VibrationDetected")]
    [InlineData("sensor.tamperDetected",    "TamperDetected")]
    [InlineData("sensor.gasDetected",       "GasDetected")]
    [InlineData("sensor.contactOpen",       "ContactOpen")]
    public void Toggle_Resolver_FieldSetFalse_ResolvesToggleFalse(string key, string fieldName)
    {
        var sensor = BuildSensorWithBoolField(fieldName, value: false);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Sensor,
            (key, CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        var entry = map[key];
        entry.Should().NotBeNull($"{key} = false must yield a non-null canonical value");
        entry!.Kind.Should().Be(CapabilityKind.Toggle, $"{key} is a binary capability → kind Toggle");
        entry.Toggle.Should().Be(false, $"{key} with field=false must carry boolean false");
    }

    [Theory]
    [InlineData("sensor.occupancyDetected")]
    [InlineData("sensor.presenceDetected")]
    [InlineData("sensor.leakDetected")]
    [InlineData("sensor.rainDetected")]
    [InlineData("sensor.freezeDetected")]
    [InlineData("sensor.vibrationDetected")]
    [InlineData("sensor.tamperDetected")]
    [InlineData("sensor.gasDetected")]
    [InlineData("sensor.contactOpen")]
    public void Toggle_Resolver_FieldNull_KeyPresentWithNullValue(string key)
    {
        var sensor = new CanonicalContracts.SensorDevice(
            Guid.NewGuid(), "hap-toggle-null", "Null Toggle Sensor", Online: true, LastUpdateUtc: Now);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Sensor,
            (key, CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor);

        map.Should().ContainKey(key,
            $"the descriptor declares {key} so the key must be emitted even when the field is null");
        map[key].Should().BeNull(
            $"a null {key.Split('.')[1]} field has no current value → the map entry value is null");
    }

    private static CanonicalContracts.SensorDevice BuildSensorWithBoolField(string fieldName, bool value)
    {
        var id = Guid.NewGuid();
        return fieldName switch
        {
            "OccupancyDetected" => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, OccupancyDetected: value),
            "PresenceDetected"  => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, PresenceDetected:  value),
            "LeakDetected"      => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, LeakDetected:      value),
            "RainDetected"      => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { RainDetected = value },
            "FreezeDetected"    => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { FreezeDetected = value },
            "VibrationDetected" => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, VibrationDetected: value),
            "TamperDetected"    => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, TamperDetected:    value),
            "GasDetected"       => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, GasDetected:       value),
            "ContactOpen"       => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, ContactOpen:       value),
            _ => throw new ArgumentOutOfRangeException(nameof(fieldName), fieldName, "Unknown sensor binary field")
        };
    }

    private static CanonicalContracts.SensorDevice BuildSensorWithField(string key, double value)
    {
        var id = Guid.NewGuid();
        return key switch
        {
            "sensor.co2"             => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Co2: value),
            "sensor.voc"             => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Voc: value),
            "sensor.pm1"             => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Pm1: value),
            "sensor.pm25"            => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Pm25: value),
            "sensor.pm10"            => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Pm10: value),
            "sensor.formaldehyde"    => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Formaldehyde: value),
            "sensor.airQualityIndex" => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, AirQualityIndex: value),
            "sensor.soilMoisture"    => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, SoilMoisture: value),
            "sensor.noise"           => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Noise: value),
            "sensor.uvIndex"         => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, UvIndex: value),
            "sensor.power"           => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Power: value),
            "sensor.energy"          => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Energy: value),
            "sensor.voltage"         => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Voltage: value),
            "sensor.current"         => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now, Current: value),
            "sensor.flow"            => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { Flow = value },
            "sensor.carbonMonoxide"  => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { CarbonMonoxide = value },
            "sensor.nitrogenDioxide" => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { NitrogenDioxide = value },
            "sensor.ozone"           => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { Ozone = value },
            "sensor.radon"           => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { Radon = value },
            "sensor.energyPrice"     => new CanonicalContracts.SensorDevice(id, "s", "S", true, Now) { EnergyPrice = value, EnergyPriceCurrency = "EUR" },
            _ => throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown sensor numeric key")
        };
    }

    [Theory]
    [InlineData("smokecodetector.endOfLife",    "EndOfLife")]
    [InlineData("smokecodetector.faultDetected", "FaultDetected")]
    [InlineData("smokecodetector.muted",         "Muted")]
    public void Smoke_Toggle_FieldSetTrue_ResolvesToggleTrue(string key, string fieldName)
    {
        var device = BuildSmokeDetectorWithBoolField(fieldName, value: true);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.SmokeCoDetector, (key, CapabilityKind.Toggle));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        map[key].Should().NotBeNull($"{key} = true must yield a non-null value");
        map[key]!.Kind.Should().Be(CapabilityKind.Toggle, $"{key} is a toggle capability");
        map[key]!.Toggle.Should().Be(true, $"{key} field=true must carry boolean true");
    }

    [Theory]
    [InlineData("smokecodetector.endOfLife",    "EndOfLife")]
    [InlineData("smokecodetector.faultDetected", "FaultDetected")]
    [InlineData("smokecodetector.muted",         "Muted")]
    public void Smoke_Toggle_FieldSetFalse_ResolvesToggleFalse(string key, string fieldName)
    {
        var device = BuildSmokeDetectorWithBoolField(fieldName, value: false);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.SmokeCoDetector, (key, CapabilityKind.Toggle));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key);
        map[key]!.Kind.Should().Be(CapabilityKind.Toggle, $"{key} is a toggle capability");
        map[key]!.Toggle.Should().Be(false, $"{key} field=false must carry boolean false");
    }

    [Theory]
    [InlineData("smokecodetector.endOfLife")]
    [InlineData("smokecodetector.faultDetected")]
    [InlineData("smokecodetector.muted")]
    public void Smoke_Toggle_FieldNull_KeyPresentWithNullValue(string key)
    {
        var device = new CanonicalContracts.SmokeCoDetectorDevice(Guid.NewGuid(), "sd", "SD", true, Now, SmokeDetected: true);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.SmokeCoDetector, (key, CapabilityKind.Toggle));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, "the descriptor declares the key so it must be emitted even when null");
        map[key].Should().BeNull($"null field has no value → null map entry");
    }

    [Theory]
    [InlineData("smokecodetector.sensitivity", "Sensitivity", "high")]
    [InlineData("smokecodetector.alarmState",  "AlarmState",  "critical")]
    [InlineData("smokecodetector.sensitivity", "Sensitivity", "low")]
    [InlineData("smokecodetector.alarmState",  "AlarmState",  "warning")]
    public void Smoke_Enum_FieldSet_ResolvesEnumWithToken(string key, string fieldName, string token)
    {
        var device = BuildSmokeDetectorWithEnumField(fieldName, token);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.SmokeCoDetector, (key, CapabilityKind.Enum));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        map[key].Should().NotBeNull($"{key} = '{token}' must yield a non-null value");
        map[key]!.Kind.Should().Be(CapabilityKind.Enum, $"{key} is an enum capability");
        map[key]!.Text.Should().Be(token, $"{key} must carry the canonical token '{token}'");
    }

    [Theory]
    [InlineData("smokecodetector.sensitivity")]
    [InlineData("smokecodetector.alarmState")]
    public void Smoke_Enum_FieldNull_KeyPresentWithNullValue(string key)
    {
        var device = new CanonicalContracts.SmokeCoDetectorDevice(Guid.NewGuid(), "sd", "SD", true, Now, SmokeDetected: true);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.SmokeCoDetector, (key, CapabilityKind.Enum));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, "the descriptor declares the key so it must be emitted even when null");
        map[key].Should().BeNull($"null enum field has no value → null map entry");
    }

    [Theory]
    [InlineData("gasdetector.gasDetected",   "GasDetected")]
    [InlineData("gasdetector.endOfLife",     "EndOfLife")]
    [InlineData("gasdetector.faultDetected", "FaultDetected")]
    [InlineData("gasdetector.muted",         "Muted")]
    public void PhaseF_Gas_Toggle_FieldSetTrue_ResolvesToggleTrue(string key, string fieldName)
    {
        var device = BuildGasDetectorWithBoolField(fieldName, value: true);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.GasDetector, (key, CapabilityKind.Toggle));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        map[key].Should().NotBeNull($"{key} = true must yield a non-null value");
        map[key]!.Kind.Should().Be(CapabilityKind.Toggle, $"{key} is a toggle capability");
        map[key]!.Toggle.Should().Be(true, $"{key} field=true must carry boolean true");
    }

    [Theory]
    [InlineData("gasdetector.gasDetected",   "GasDetected")]
    [InlineData("gasdetector.endOfLife",     "EndOfLife")]
    [InlineData("gasdetector.faultDetected", "FaultDetected")]
    [InlineData("gasdetector.muted",         "Muted")]
    public void PhaseF_Gas_Toggle_FieldSetFalse_ResolvesToggleFalse(string key, string fieldName)
    {
        var device = BuildGasDetectorWithBoolField(fieldName, value: false);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.GasDetector, (key, CapabilityKind.Toggle));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key);
        map[key]!.Kind.Should().Be(CapabilityKind.Toggle, $"{key} is a toggle capability");
        map[key]!.Toggle.Should().Be(false, $"{key} field=false must carry boolean false");
    }

    [Theory]
    [InlineData("gasdetector.endOfLife")]
    [InlineData("gasdetector.faultDetected")]
    [InlineData("gasdetector.muted")]
    public void PhaseF_Gas_Toggle_FieldNull_KeyPresentWithNullValue(string key)
    {
        var device = new CanonicalContracts.GasDetectorDevice(Guid.NewGuid(), "gd", "GD", true, Now, GasDetected: true);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.GasDetector, (key, CapabilityKind.Toggle));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, "the descriptor declares the key so it must be emitted even when null");
        map[key].Should().BeNull("null field has no value → null map entry");
    }

    [Fact]
    public void PhaseF_Gas_Concentration_FieldSet_ResolvesNumber()
    {
        var device = new CanonicalContracts.GasDetectorDevice(Guid.NewGuid(), "gd", "GD", true, Now,
            GasDetected: true, GasConcentration: 412.0);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.GasDetector,
            ("gasdetector.gasConcentration", CapabilityKind.Number));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey("gasdetector.gasConcentration");
        map["gasdetector.gasConcentration"].Should().NotBeNull();
        map["gasdetector.gasConcentration"]!.Kind.Should().Be(CapabilityKind.Number);
        map["gasdetector.gasConcentration"]!.Number.Should().Be(412.0, "the ppm value resolves as the canonical Number");
    }

    [Theory]
    [InlineData("gasdetector.sensitivity", "Sensitivity", "high")]
    [InlineData("gasdetector.alarmState",  "AlarmState",  "critical")]
    public void PhaseF_Gas_Enum_FieldSet_ResolvesEnumWithToken(string key, string fieldName, string token)
    {
        var device = BuildGasDetectorWithEnumField(fieldName, token);

        var descriptor = CanonicalAvailabilityDescriptor(DeviceType.GasDetector, (key, CapabilityKind.Enum));
        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map.Should().ContainKey(key, $"descriptor declares {key} so the key must be present");
        map[key].Should().NotBeNull($"{key} = '{token}' must yield a non-null value");
        map[key]!.Kind.Should().Be(CapabilityKind.Enum, $"{key} is an enum capability");
        map[key]!.Text.Should().Be(token, $"{key} must carry the canonical token '{token}'");
    }

    private static CanonicalContracts.SmokeCoDetectorDevice BuildSmokeDetectorWithBoolField(
        string fieldName, bool value)
    {
        var id = Guid.NewGuid();
        return fieldName switch
        {
            "EndOfLife"     => new CanonicalContracts.SmokeCoDetectorDevice(id, "sd", "SD", true, Now, SmokeDetected: true, EndOfLife:     value),
            "FaultDetected" => new CanonicalContracts.SmokeCoDetectorDevice(id, "sd", "SD", true, Now, SmokeDetected: true, FaultDetected: value),
            "Muted"         => new CanonicalContracts.SmokeCoDetectorDevice(id, "sd", "SD", true, Now, SmokeDetected: true, Muted:         value),
            _ => throw new ArgumentOutOfRangeException(nameof(fieldName), fieldName, "Unknown smoke detector bool field")
        };
    }

    private static CanonicalContracts.SmokeCoDetectorDevice BuildSmokeDetectorWithEnumField(
        string fieldName, string token)
    {
        var id = Guid.NewGuid();
        return fieldName switch
        {
            "Sensitivity" => new CanonicalContracts.SmokeCoDetectorDevice(id, "sd", "SD", true, Now, SmokeDetected: true, Sensitivity: token),
            "AlarmState"  => new CanonicalContracts.SmokeCoDetectorDevice(id, "sd", "SD", true, Now, SmokeDetected: true, AlarmState:  token),
            _ => throw new ArgumentOutOfRangeException(nameof(fieldName), fieldName, "Unknown smoke detector enum field")
        };
    }

    private static CanonicalContracts.GasDetectorDevice BuildGasDetectorWithBoolField(
        string fieldName, bool value)
    {
        var id = Guid.NewGuid();
        return fieldName switch
        {
            "GasDetected"   => new CanonicalContracts.GasDetectorDevice(id, "gd", "GD", true, Now, GasDetected:   value),
            "EndOfLife"     => new CanonicalContracts.GasDetectorDevice(id, "gd", "GD", true, Now, GasDetected: true, EndOfLife:     value),
            "FaultDetected" => new CanonicalContracts.GasDetectorDevice(id, "gd", "GD", true, Now, GasDetected: true, FaultDetected: value),
            "Muted"         => new CanonicalContracts.GasDetectorDevice(id, "gd", "GD", true, Now, GasDetected: true, Muted:         value),
            _ => throw new ArgumentOutOfRangeException(nameof(fieldName), fieldName, "Unknown gas detector bool field")
        };
    }

    private static CanonicalContracts.GasDetectorDevice BuildGasDetectorWithEnumField(
        string fieldName, string token)
    {
        var id = Guid.NewGuid();
        return fieldName switch
        {
            "Sensitivity" => new CanonicalContracts.GasDetectorDevice(id, "gd", "GD", true, Now, GasDetected: true, Sensitivity: token),
            "AlarmState"  => new CanonicalContracts.GasDetectorDevice(id, "gd", "GD", true, Now, GasDetected: true, AlarmState:  token),
            _ => throw new ArgumentOutOfRangeException(nameof(fieldName), fieldName, "Unknown gas detector enum field")
        };
    }

    [Fact]
    public void Light_effect_is_emitted_as_OpenEnum_in_the_state_map()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fx", "Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Effect: "colorloop");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light,
            ("light.isOn", CapabilityKind.Toggle),
            ("light.effect", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map.Should().ContainKey("light.effect");
        var entry = map["light.effect"];
        entry.Should().NotBeNull();
        entry!.Kind.Should().Be(CapabilityKind.OpenEnum);
        entry.Text.Should().Be("colorloop");
    }

    [Fact]
    public void Light_effect_speed_is_emitted_as_Number_in_the_state_map()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fx", "Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Effect: "rainbow")
        { EffectSpeed = 55 };

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light,
            ("light.isOn", CapabilityKind.Toggle),
            ("light.effectSpeed", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map.Should().ContainKey("light.effectSpeed");
        var entry = map["light.effectSpeed"]!;
        entry.Kind.Should().Be(CapabilityKind.Number);
        entry.Number.Should().Be(55);
    }

    [Fact]
    public void Light_music_mode_and_effect_are_emitted_in_the_state_map()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fx", "Strip", Online: true, LastUpdateUtc: Now,
            IsOn: true, Effect: "rainbow")
        { MusicMode = true, MusicEffect = "pulse" };

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light,
            ("light.musicMode", CapabilityKind.Toggle),
            ("light.musicEffect", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map["light.musicMode"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["light.musicMode"]!.Toggle.Should().BeTrue();
        map["light.musicEffect"]!.Kind.Should().Be(CapabilityKind.OpenEnum);
        map["light.musicEffect"]!.Text.Should().Be("pulse");
    }

    [Fact]
    public void A_light_that_reports_no_music_mode_reads_null_for_it()
    {
        var light = new CanonicalContracts.LightDevice(
            Guid.NewGuid(), "light-fx", "Strip", Online: true, LastUpdateUtc: Now, IsOn: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Light, ("light.musicMode", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(light), descriptor);

        map["light.musicMode"].Should().BeNull();
    }

    [Fact]
    public void Fan_presetMode_is_emitted_as_OpenEnum_in_the_state_map()
    {
        var fan = new CanonicalContracts.FanDevice(
            Guid.NewGuid(), "fan-1", "Ceiling Fan", Online: true, LastUpdateUtc: Now,
            IsOn: true, PresetMode: "eco");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Fan,
            ("fan.isOn", CapabilityKind.Toggle),
            ("fan.presetMode", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(fan), descriptor);

        map.Should().ContainKey("fan.presetMode");
        var entry = map["fan.presetMode"];
        entry.Should().NotBeNull();
        entry!.Kind.Should().Be(CapabilityKind.OpenEnum);
        entry.Text.Should().Be("eco");
    }

    [Fact]
    public void Fan_presetMode_null_emits_key_with_null_value()
    {
        var fan = new CanonicalContracts.FanDevice(
            Guid.NewGuid(), "fan-1", "Ceiling Fan", Online: true, LastUpdateUtc: Now,
            IsOn: true, PresetMode: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Fan,
            ("fan.presetMode", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(fan), descriptor);

        map.Should().ContainKey("fan.presetMode", "presence from descriptor regardless of value");
        map["fan.presetMode"].Should().BeNull("no current preset mode value");
    }

    [Fact]
    public void Chime_Settings_ResolveAndTheCommandCarriesNoState()
    {
        var chime = new CanonicalContracts.ChimeDevice(
            Guid.NewGuid(), "chime-1", "Chime", Online: true, LastUpdateUtc: Now,
            Command: "play", Sound: "ding", Enabled: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Chime,
            ("chime.command", CapabilityKind.Enum),
            ("chime.sound", CapabilityKind.OpenEnum),
            ("chime.enabled", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(chime), descriptor);

        map["chime.sound"]!.Text.Should().Be("ding");
        map["chime.enabled"]!.Toggle.Should().Be(true);
        map["chime.command"].Should().BeNull("a chime plays once and keeps no command state");
    }

    [Fact]
    public void Sensor_EnergyPriceCurrency_ResolvesItsIsoCodeAsText()
    {
        var sensor = new CanonicalContracts.SensorDevice(Guid.NewGuid(), "tariff-1", "Tariff", Online: true, LastUpdateUtc: Now)
        {
            EnergyPrice = 0.2734,
            EnergyPriceCurrency = "PLN",
        };

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Sensor,
            ("sensor.energyPrice", CapabilityKind.Number),
            ("sensor.energyPriceCurrency", CapabilityKind.Text));

        var map = CanonicalDeviceStateMap.Build(StateOf(sensor), descriptor);

        map["sensor.energyPrice"]!.Number.Should().Be(0.2734);
        map["sensor.energyPriceCurrency"]!.Kind.Should().Be(CapabilityKind.Text);
        map["sensor.energyPriceCurrency"]!.Text.Should().Be("PLN");
    }

    [Fact]
    public void Appliance_ProgrammeState_ResolvesAndTheCommandCarriesNoState()
    {
        var washer = new CanonicalContracts.ApplianceDevice(
            Guid.NewGuid(), "washer-1", "Washer", Online: true, LastUpdateUtc: Now,
            DeviceClass: "laundry_washer", OperationalState: "running", Command: "start", Mode: "Cotton 40",
            Phase: "Rinse", RemainingTime: 1800, Error: null, IsOn: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Appliance,
            ("appliance.deviceClass", CapabilityKind.Enum),
            ("appliance.operationalState", CapabilityKind.Enum),
            ("appliance.command", CapabilityKind.Enum),
            ("appliance.mode", CapabilityKind.OpenEnum),
            ("appliance.phase", CapabilityKind.Text),
            ("appliance.remainingTime", CapabilityKind.Number),
            ("appliance.error", CapabilityKind.Text),
            ("appliance.isOn", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(washer), descriptor);

        map["appliance.deviceClass"]!.Text.Should().Be("laundry_washer");
        map["appliance.operationalState"]!.Text.Should().Be("running");
        map["appliance.mode"]!.Text.Should().Be("Cotton 40");
        map["appliance.phase"]!.Text.Should().Be("Rinse");
        map["appliance.remainingTime"]!.Number.Should().Be(1800);
        map["appliance.isOn"]!.Toggle.Should().Be(true);
        map["appliance.error"].Should().BeNull("the washer reports no error");
        map["appliance.command"].Should().BeNull("a command verb is written, never read back");
    }

    [Fact]
    public void Appliance_UnknownOperationalState_StaysNull()
    {
        var oven = new CanonicalContracts.ApplianceDevice(
            Guid.NewGuid(), "oven-1", "Oven", Online: true, LastUpdateUtc: Now, DeviceClass: "oven");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Appliance,
            ("appliance.operationalState", CapabilityKind.Enum),
            ("appliance.isOn", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(oven), descriptor);

        map.Should().ContainKey("appliance.operationalState");
        map["appliance.operationalState"].Should().BeNull("a state outside the four base Matter values reads as unknown");
        map["appliance.isOn"].Should().BeNull();
    }

    [Fact]
    public void AirPurifier_FanReadingsAndFilters_ResolveAndTheCommandCarriesNoState()
    {
        var purifier = new CanonicalContracts.AirPurifierDevice(
            Guid.NewGuid(), "purifier-1", "Purifier", Online: true, LastUpdateUtc: Now,
            IsOn: true, FanMode: "auto", Percent: 60, PresetMode: "sleep", Pm25: 8.5, AirQuality: "good",
            HepaFilterLife: 72, HepaFilterChange: "warning", Command: "reset_hepa_filter");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.AirPurifier,
            ("airpurifier.isOn", CapabilityKind.Toggle),
            ("airpurifier.fanMode", CapabilityKind.Enum),
            ("airpurifier.percent", CapabilityKind.Number),
            ("airpurifier.presetMode", CapabilityKind.OpenEnum),
            ("airpurifier.oscillating", CapabilityKind.Toggle),
            ("airpurifier.pm25", CapabilityKind.Number),
            ("airpurifier.airQuality", CapabilityKind.Enum),
            ("airpurifier.hepaFilterLife", CapabilityKind.Number),
            ("airpurifier.hepaFilterChange", CapabilityKind.Enum),
            ("airpurifier.carbonFilterLife", CapabilityKind.Number),
            ("airpurifier.command", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(purifier), descriptor);

        map["airpurifier.isOn"]!.Toggle.Should().Be(true);
        map["airpurifier.fanMode"]!.Text.Should().Be("auto");
        map["airpurifier.percent"]!.Number.Should().Be(60);
        map["airpurifier.presetMode"]!.Text.Should().Be("sleep");
        map["airpurifier.pm25"]!.Number.Should().Be(8.5);
        map["airpurifier.airQuality"]!.Text.Should().Be("good");
        map["airpurifier.hepaFilterLife"]!.Number.Should().Be(72);
        map["airpurifier.hepaFilterChange"]!.Text.Should().Be("warning");
        map["airpurifier.oscillating"].Should().BeNull("the purifier reports no oscillation");
        map["airpurifier.carbonFilterLife"].Should().BeNull("the purifier reports no carbon filter");
        map["airpurifier.command"].Should().BeNull("a filter reset is written, never read back");
    }

    [Fact]
    public void AirPurifier_EveryDeclaredMemberResolvesItsReportedValue()
    {
        var purifier = new CanonicalContracts.AirPurifierDevice(
            Guid.NewGuid(), "purifier-1", "Purifier", Online: true, LastUpdateUtc: Now,
            IsOn: true, FanMode: "auto", Oscillating: true, Percent: 60, PresetMode: "sleep", Direction: "reverse",
            Temperature: 21.5, Humidity: 45, Co2: 800, Voc: 120, Pm1: 3, Pm25: 8.5, Pm10: 12, Formaldehyde: 0.02,
            AirQualityIndex: 42, AirQuality: "good", HepaFilterLife: 72, CarbonFilterLife: 90,
            HepaFilterChange: "warning", CarbonFilterChange: "ok");

        var numbers = new Dictionary<string, double>
        {
            ["airpurifier.percent"] = 60, ["airpurifier.temperature"] = 21.5, ["airpurifier.humidity"] = 45,
            ["airpurifier.co2"] = 800, ["airpurifier.voc"] = 120, ["airpurifier.pm1"] = 3, ["airpurifier.pm25"] = 8.5,
            ["airpurifier.pm10"] = 12, ["airpurifier.formaldehyde"] = 0.02, ["airpurifier.airQualityIndex"] = 42,
            ["airpurifier.hepaFilterLife"] = 72, ["airpurifier.carbonFilterLife"] = 90,
        };
        var enums = new Dictionary<string, string>
        {
            ["airpurifier.fanMode"] = "auto", ["airpurifier.direction"] = "reverse", ["airpurifier.airQuality"] = "good",
            ["airpurifier.hepaFilterChange"] = "warning", ["airpurifier.carbonFilterChange"] = "ok",
        };
        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.AirPurifier,
            new (string Key, CapabilityKind Kind)[]
            {
                ("airpurifier.isOn", CapabilityKind.Toggle),
                ("airpurifier.oscillating", CapabilityKind.Toggle),
                ("airpurifier.presetMode", CapabilityKind.OpenEnum),
            }
            .Concat(numbers.Keys.Select(key => (key, CapabilityKind.Number)))
            .Concat(enums.Keys.Select(key => (key, CapabilityKind.Enum)))
            .ToArray());

        var map = CanonicalDeviceStateMap.Build(StateOf(purifier), descriptor);

        map["airpurifier.isOn"]!.Toggle.Should().Be(true);
        map["airpurifier.oscillating"]!.Toggle.Should().Be(true);
        map["airpurifier.presetMode"]!.Text.Should().Be("sleep");
        foreach (var (key, number) in numbers)
        {
            map[key]!.Number.Should().Be(number, key);
        }
        foreach (var (key, text) in enums)
        {
            map[key]!.Text.Should().Be(text, key);
        }
    }

    [Fact]
    public void Siren_IsOn_ResolvesToggle()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-1", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.isOn", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.isOn");
        map["siren.isOn"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["siren.isOn"]!.Toggle.Should().Be(true, "IsOn=true → Toggle=true");
    }

    [Fact]
    public void Siren_Tone_ResolvesOpenEnum()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-2", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: true, Tone: "emergency");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.isOn", CapabilityKind.Toggle),
            ("siren.tone", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.tone");
        var entry = map["siren.tone"];
        entry.Should().NotBeNull();
        entry!.Kind.Should().Be(CapabilityKind.OpenEnum, "siren.tone is an OpenEnum capability");
        entry.Text.Should().Be("emergency", "the vendor tone string is surfaced as-is");
    }

    [Fact]
    public void Siren_Tone_Null_KeyPresentWithNullValue()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-3", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: false, Tone: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.tone", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.tone", "presence comes from descriptor regardless of value");
        map["siren.tone"].Should().BeNull("Tone=null → null map entry");
    }

    [Fact]
    public void Siren_Volume_ResolvesNumber()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-4", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: true, Volume: 80);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.volume", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.volume");
        map["siren.volume"]!.Kind.Should().Be(CapabilityKind.Number);
        map["siren.volume"]!.Number.Should().Be(80, "Volume=80 percent is surfaced as-is");
    }

    [Fact]
    public void Siren_Duration_ResolvesNumber()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-5", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: true, Duration: 120);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.duration", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.duration");
        map["siren.duration"]!.Kind.Should().Be(CapabilityKind.Number);
        map["siren.duration"]!.Number.Should().Be(120, "Duration=120 seconds is surfaced as-is");
    }

    [Fact]
    public void F_Siren_Strobe_ResolvesToggle()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-6", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: true, Strobe: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.strobe", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.strobe");
        map["siren.strobe"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["siren.strobe"]!.Toggle.Should().Be(true, "Strobe=true → Toggle=true");
    }

    [Fact]
    public void F_Siren_Strobe_Null_KeyPresentWithNullValue()
    {
        var siren = new CanonicalContracts.SirenDevice(
            Guid.NewGuid(), "siren-7", "Siren", Online: true, LastUpdateUtc: Now,
            IsOn: false, Strobe: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Siren,
            ("siren.strobe", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(siren), descriptor);

        map.Should().ContainKey("siren.strobe", "presence comes from descriptor regardless of value");
        map["siren.strobe"].Should().BeNull("Strobe=null → null map entry");
    }

        [Fact]
    public void Channel_labels_without_declarations_project_their_gangs()
    {
        var switchDevice = new CanonicalContracts.SwitchDevice(
            Guid.NewGuid(), "switch-leg", "Light Switch", Online: true, LastUpdateUtc: Now,
            Channels: [
                new(0, false, "Kitchen"),
                new(1, false, "Dining"),
                new(5, false, "Outdoor"),
            ]);

        var descriptor = new CapabilityAvailabilityDescriptor(
            DeviceType.Switch,
            [new CapabilityAvailability("switch.channels", CapabilityKind.Channel, true, "Channels")
            {
                ChannelLabels = [
                    new ChannelLabel(0, "Kitchen"),
                    new ChannelLabel(1, "Dining"),
                ],
            }]);

        var state = CanonicalDeviceStateReader.From(switchDevice);
        var map = CanonicalDeviceStateMap.Build(state, descriptor);

        map.Should().ContainKey("switch.channels[0].isOn");
        map["switch.channels[0].isOn"]!.Toggle.Should().BeFalse("state at index 0 is false");

        map.Should().ContainKey("switch.channels[1].isOn");
        map["switch.channels[1].isOn"]!.Toggle.Should().BeFalse("state at index 1 is false");

        map.Should().NotContainKey("switch.channels[5].isOn", "undeclared gangs do not project to the map");
    }

    [Fact]
    public void Valve_isOpen_True_Resolves_Toggle_True()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-1", "Garden Tap", Online: true, LastUpdateUtc: Now,
            IsOpen: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.isOpen", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map.Should().ContainKey("valve.isOpen");
        map["valve.isOpen"].Should().NotBeNull("IsOpen=true yields a non-null canonical value");
        map["valve.isOpen"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["valve.isOpen"]!.Toggle.Should().Be(true, "IsOpen=true → Toggle true");
    }

    [Fact]
    public void Valve_isOpen_False_Resolves_Toggle_False()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-2", "Garden Tap", Online: true, LastUpdateUtc: Now,
            IsOpen: false);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.isOpen", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map["valve.isOpen"]!.Toggle.Should().Be(false, "IsOpen=false → Toggle false");
    }

    [Fact]
    public void Valve_state_Set_Resolves_Enum_With_Canonical_Token()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-3", "Pool Valve", Online: true, LastUpdateUtc: Now,
            IsOpen: false, State: CanonicalContracts.ValveStateTokens.Opening);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.isOpen", CapabilityKind.Toggle),
            ("valve.state", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map.Should().ContainKey("valve.state");
        map["valve.state"].Should().NotBeNull("State='opening' yields a non-null value");
        map["valve.state"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["valve.state"]!.Text.Should().Be("opening", "the canonical token is never a vendor string");
    }

    [Fact]
    public void Valve_state_Null_KeyPresentWithNullValue()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-4", "Pool Valve", Online: true, LastUpdateUtc: Now,
            IsOpen: false, State: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.state", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map.Should().ContainKey("valve.state", "the descriptor declares the key so it must be emitted even when null");
        map["valve.state"].Should().BeNull("null State has no current value → null map entry");
    }

    [Fact]
    public void Valve_position_Set_Resolves_Number_With_Correct_Value()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-5", "Pool Valve", Online: true, LastUpdateUtc: Now,
            IsOpen: true, Position: 42);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.position", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map.Should().ContainKey("valve.position");
        map["valve.position"]!.Kind.Should().Be(CapabilityKind.Number);
        map["valve.position"]!.Number.Should().Be(42, "the canonical percent value");
    }

    [Fact]
    public void Valve_batteryLow_True_Resolves_Toggle_True()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-6", "Pool Valve", Online: true, LastUpdateUtc: Now,
            IsOpen: true, BatteryLow: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.batteryLow", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map.Should().ContainKey("valve.batteryLow");
        map["valve.batteryLow"].Should().NotBeNull("BatteryLow=true yields a non-null value");
        map["valve.batteryLow"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["valve.batteryLow"]!.Toggle.Should().Be(true, "BatteryLow=true → Toggle true");
    }

    [Fact]
    public void Valve_batteryLow_Null_KeyPresentWithNullValue()
    {
        var valve = new CanonicalContracts.ValveDevice(
            Guid.NewGuid(), "valve-7", "Pool Valve", Online: true, LastUpdateUtc: Now,
            IsOpen: false, BatteryLow: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Valve,
            ("valve.batteryLow", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(valve), descriptor);

        map.Should().ContainKey("valve.batteryLow", "the descriptor declares the key so it must be emitted even when null");
        map["valve.batteryLow"].Should().BeNull("null BatteryLow has no current value → null map entry");
    }

    [Fact]
    public void WaterHeater_isOn_True_Resolves_Toggle_True()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-1", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.isOn", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.isOn");
        map["waterheater.isOn"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["waterheater.isOn"]!.Toggle.Should().Be(true, "IsOn=true → Toggle true");
    }

    [Fact]
    public void WaterHeater_currentTemperature_Resolves_Number_Celsius()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-2", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: true, CurrentTemperature: 48.5);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.currentTemperature", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.currentTemperature");
        map["waterheater.currentTemperature"]!.Kind.Should().Be(CapabilityKind.Number);
        map["waterheater.currentTemperature"]!.Number.Should().Be(48.5, "the canonical °C value");
    }

    [Fact]
    public void WaterHeater_targetTemperature_Resolves_Number_Celsius()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-3", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: true, TargetTemperature: 60);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.targetTemperature", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.targetTemperature");
        map["waterheater.targetTemperature"]!.Number.Should().Be(60, "the canonical °C setpoint");
    }

    [Fact]
    public void WaterHeater_mode_Resolves_OpenEnum_VerbatimVendorString()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-4", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: true, Mode: "heat_pump");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.mode", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.mode");
        var entry = map["waterheater.mode"];
        entry.Should().NotBeNull();
        entry!.Kind.Should().Be(CapabilityKind.OpenEnum, "waterheater.mode is an OpenEnum capability");
        entry.Text.Should().Be("heat_pump", "the driver mode string is surfaced as-is, never a closed token");
    }

    [Fact]
    public void WaterHeater_mode_Null_KeyPresentWithNullValue()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-5", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: false, Mode: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.mode", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.mode", "presence comes from descriptor regardless of value");
        map["waterheater.mode"].Should().BeNull("Mode=null → null map entry");
    }

    [Fact]
    public void WaterHeater_awayMode_True_Resolves_Toggle_True()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-6", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: true, AwayMode: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.awayMode", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.awayMode");
        map["waterheater.awayMode"].Should().NotBeNull("AwayMode=true yields a non-null value");
        map["waterheater.awayMode"]!.Toggle.Should().Be(true, "AwayMode=true → Toggle true");
    }

    [Fact]
    public void WaterHeater_awayMode_Null_KeyPresentWithNullValue()
    {
        var wh = new CanonicalContracts.WaterHeaterDevice(
            Guid.NewGuid(), "wh-7", "Boiler", Online: true, LastUpdateUtc: Now,
            IsOn: false, AwayMode: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.WaterHeater,
            ("waterheater.awayMode", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(wh), descriptor);

        map.Should().ContainKey("waterheater.awayMode", "the descriptor declares the key so it must be emitted even when null");
        map["waterheater.awayMode"].Should().BeNull("null AwayMode has no current value → null map entry");
    }

    [Fact]
    public void Vacuum_activity_Set_Resolves_Enum_With_Canonical_Token()
    {
        var vacuum = new CanonicalContracts.VacuumDevice(
            Guid.NewGuid(), "vacuum-1", "Robovac", Online: true, LastUpdateUtc: Now,
            Activity: CanonicalContracts.VacuumActivityTokens.Cleaning);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Vacuum,
            ("vacuum.activity", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(vacuum), descriptor);

        map.Should().ContainKey("vacuum.activity");
        map["vacuum.activity"].Should().NotBeNull("Activity='cleaning' yields a non-null value");
        map["vacuum.activity"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["vacuum.activity"]!.Text.Should().Be("cleaning", "the canonical activity token surfaces as the Enum text");
    }

    [Fact]
    public void Vacuum_fanSpeed_Set_Resolves_OpenEnum_Verbatim()
    {
        var vacuum = new CanonicalContracts.VacuumDevice(
            Guid.NewGuid(), "vacuum-2", "Robovac", Online: true, LastUpdateUtc: Now,
            FanSpeed: "turbo");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Vacuum,
            ("vacuum.fanSpeed", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(vacuum), descriptor);

        map.Should().ContainKey("vacuum.fanSpeed");
        map["vacuum.fanSpeed"].Should().NotBeNull("FanSpeed='turbo' yields a non-null value");
        map["vacuum.fanSpeed"]!.Kind.Should().Be(CapabilityKind.OpenEnum);
        map["vacuum.fanSpeed"]!.Text.Should().Be("turbo", "the OpenEnum speed string surfaces verbatim");
    }

    [Fact]
    public void Vacuum_batteryLevel_Set_Resolves_Number()
    {
        var vacuum = new CanonicalContracts.VacuumDevice(
            Guid.NewGuid(), "vacuum-3", "Robovac", Online: true, LastUpdateUtc: Now,
            BatteryLevel: 84);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Vacuum,
            ("vacuum.batteryLevel", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(vacuum), descriptor);

        map.Should().ContainKey("vacuum.batteryLevel");
        map["vacuum.batteryLevel"].Should().NotBeNull();
        map["vacuum.batteryLevel"]!.Kind.Should().Be(CapabilityKind.Number);
        map["vacuum.batteryLevel"]!.Number.Should().Be(84d, "the battery percent surfaces as the Number value");
    }

    [Fact]
    public void Vacuum_command_WriteOnly_KeyPresentWithNullValue_OnReadPath()
    {
        var vacuum = new CanonicalContracts.VacuumDevice(
            Guid.NewGuid(), "vacuum-4", "Robovac", Online: true, LastUpdateUtc: Now,
            Command: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Vacuum,
            ("vacuum.command", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(vacuum), descriptor);

        map.Should().ContainKey("vacuum.command", "the descriptor declares the controllable command key");
        map["vacuum.command"].Should().BeNull("write-only command has no read-back value → null map entry");
    }

    [Fact]
    public void MediaPlayer_state_is_the_canonical_playback_token()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-1", "Living Room Speaker", Online: true, LastUpdateUtc: Now,
            State: MediaPlayerStateTokens.Playing);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.MediaPlayer,
            ("mediaplayer.state", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(media), descriptor);

        map.Should().ContainKey("mediaplayer.state");
        map["mediaplayer.state"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["mediaplayer.state"]!.Text.Should().Be("playing", "the canonical playback token is surfaced verbatim");
    }

    [Fact]
    public void MediaPlayer_volume_is_the_canonical_percent_number()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-2", "Speaker", Online: true, LastUpdateUtc: Now,
            Volume: 35);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.MediaPlayer,
            ("mediaplayer.volume", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(media), descriptor);

        map["mediaplayer.volume"]!.Kind.Should().Be(CapabilityKind.Number);
        map["mediaplayer.volume"]!.Number.Should().Be(35);
    }

    [Fact]
    public void MediaPlayer_isMuted_surfaces_as_a_toggle()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-3", "Speaker", Online: true, LastUpdateUtc: Now,
            IsMuted: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.MediaPlayer,
            ("mediaplayer.isMuted", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(media), descriptor);

        map["mediaplayer.isMuted"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["mediaplayer.isMuted"]!.Toggle.Should().Be(true);
    }

    [Fact]
    public void MediaPlayer_source_is_an_openEnum_carrying_the_driver_string()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-4", "Receiver", Online: true, LastUpdateUtc: Now,
            Source: "Bluetooth");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.MediaPlayer,
            ("mediaplayer.source", CapabilityKind.OpenEnum));

        var map = CanonicalDeviceStateMap.Build(StateOf(media), descriptor);

        map["mediaplayer.source"]!.Kind.Should().Be(CapabilityKind.OpenEnum);
        map["mediaplayer.source"]!.Text.Should().Be("Bluetooth", "the OpenEnum value is the device string, verbatim");
    }

    [Fact]
    public void MediaPlayer_mediaTitle_surfaces_as_read_only_text()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-5", "Speaker", Online: true, LastUpdateUtc: Now,
            MediaTitle: "Aerodynamic");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.MediaPlayer,
            ("mediaplayer.mediaTitle", CapabilityKind.Text));

        var map = CanonicalDeviceStateMap.Build(StateOf(media), descriptor);

        map["mediaplayer.mediaTitle"]!.Kind.Should().Be(CapabilityKind.Text);
        map["mediaplayer.mediaTitle"]!.Text.Should().Be("Aerodynamic");
    }

    [Fact]
    public void MediaPlayer_command_is_write_only_so_its_key_is_present_but_valueless()
    {
        var media = new CanonicalContracts.MediaPlayerDevice(
            Guid.NewGuid(), "media-6", "Speaker", Online: true, LastUpdateUtc: Now,
            State: MediaPlayerStateTokens.Idle );

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.MediaPlayer,
            ("mediaplayer.command", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(media), descriptor);

        map.Should().ContainKey("mediaplayer.command", "the descriptor declares the transport command key");
        map["mediaplayer.command"].Should().BeNull("a write-only command has no reported current value");
    }

    [Theory]
    [InlineData("disarmed")]
    [InlineData("armed_home")]
    [InlineData("armed_away")]
    [InlineData("armed_night")]
    [InlineData("armed_vacation")]
    [InlineData("armed_custom_bypass")]
    [InlineData("pending")]
    [InlineData("arming")]
    [InlineData("disarming")]
    [InlineData("triggered")]
    public void AlarmControlPanel_state_resolves_every_canonical_token(string token)
    {
        var panel = new CanonicalContracts.AlarmControlPanelDevice(
            Guid.NewGuid(), "alarm-1", "Keypad", Online: true, LastUpdateUtc: Now, State: token);

        var resolved = StateOf(panel).TryGetEnum("alarmcontrolpanel.state", out var canonical);

        resolved.Should().BeTrue("alarmcontrolpanel.state is an Enum capability on the panel");
        canonical.Should().Be(token, "the resolver surfaces the canonical token verbatim");
    }

    [Fact]
    public void AlarmControlPanel_state_surfaces_through_the_canonical_map_as_an_enum()
    {
        var panel = new CanonicalContracts.AlarmControlPanelDevice(
            Guid.NewGuid(), "alarm-2", "Keypad", Online: true, LastUpdateUtc: Now,
            State: CanonicalContracts.AlarmControlPanelStateTokens.ArmedAway, BatteryLow: true);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.AlarmControlPanel,
            ("alarmcontrolpanel.state", CapabilityKind.Enum),
            ("alarmcontrolpanel.batteryLow", CapabilityKind.Toggle));

        var map = CanonicalDeviceStateMap.Build(StateOf(panel), descriptor);

        map["alarmcontrolpanel.state"].Should().NotBeNull();
        map["alarmcontrolpanel.state"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["alarmcontrolpanel.state"]!.Text.Should().Be("armed_away", "the canonical token, never the vendor arm string");
        map["alarmcontrolpanel.batteryLow"]!.Toggle.Should().Be(true);
    }

    [Fact]
    public void AlarmControlPanel_batteryLow_absent_when_descriptor_omits_it()
    {
        var panel = new CanonicalContracts.AlarmControlPanelDevice(
            Guid.NewGuid(), "alarm-3", "Keypad", Online: true, LastUpdateUtc: Now,
            State: CanonicalContracts.AlarmControlPanelStateTokens.Disarmed, BatteryLow: null);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.AlarmControlPanel,
            ("alarmcontrolpanel.state", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(panel), descriptor);

        map.Should().ContainKey("alarmcontrolpanel.state");
        map.Should().NotContainKey("alarmcontrolpanel.batteryLow", "an undeclared optional capability is not in the map");
    }

    [Fact]
    public void Camera_state_resolves_toggles_enums_and_numbers()
    {
        var device = new CanonicalContracts.CameraDevice(
            Guid.NewGuid(), "cam-1", "Front door", Online: true, LastUpdateUtc: null,
            StreamState: CanonicalContracts.CameraStreamStateTokens.Streaming,
            Motion: true,
            Zoom: 40,
            NightVision: CanonicalContracts.TriStateAutoTokens.Auto);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Camera,
            ("camera.streamState", CapabilityKind.Enum),
            ("camera.motion", CapabilityKind.Toggle),
            ("camera.zoom", CapabilityKind.Number),
            ("camera.nightVision", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map["camera.streamState"].Should().NotBeNull();
        map["camera.streamState"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["camera.streamState"]!.Text.Should().Be("streaming", "the canonical token, never a vendor stream string");
        map["camera.motion"].Should().NotBeNull();
        map["camera.motion"]!.Kind.Should().Be(CapabilityKind.Toggle);
        map["camera.motion"]!.Toggle.Should().BeTrue();
        map["camera.zoom"].Should().NotBeNull();
        map["camera.zoom"]!.Kind.Should().Be(CapabilityKind.Number);
        map["camera.zoom"]!.Number.Should().Be(40, "zoom is the canonical percent");
        map["camera.nightVision"].Should().NotBeNull();
        map["camera.nightVision"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["camera.nightVision"]!.Text.Should().Be("auto");

        map.Should().NotContainKey("camera.pan", "pan is unset, so it is not a capability of this instance");
        StateOf(device).TryGetValue("camera.pan", out _)
            .Should().BeFalse("an unset optional member must resolve to nothing, never to a present null");
        StateOf(device).TryGetNumber("camera.pan", out _).Should().BeFalse();
    }

    [Fact]
    public void Camera_statusLightBrightness_resolves_as_an_enum_token()
    {
        var device = new CanonicalContracts.CameraDevice(
            Guid.NewGuid(), "cam-1", "Front door", Online: true, LastUpdateUtc: null,
            StatusLight: true,
            StatusLightBrightness: CanonicalContracts.ThreeLevelAutoTokens.Medium);

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.Camera,
            ("camera.statusLight", CapabilityKind.Toggle),
            ("camera.statusLightBrightness", CapabilityKind.Enum));

        var map = CanonicalDeviceStateMap.Build(StateOf(device), descriptor);

        map["camera.statusLightBrightness"].Should().NotBeNull();
        map["camera.statusLightBrightness"]!.Kind.Should().Be(CapabilityKind.Enum);
        map["camera.statusLightBrightness"]!.Text.Should().Be("medium");
        StateOf(device).TryGetEnum("camera.statusLightBrightness", out var level).Should().BeTrue();
        level.Should().Be("medium");
    }

    [Fact]
    public void Camera_canonical_state_round_trips_through_the_reader()
    {
        var camera = new CanonicalContracts.CameraDevice(
            Guid.NewGuid(), "cam-src", "Driveway Camera", Online: true, LastUpdateUtc: Now,
            StreamState: CanonicalContracts.CameraStreamStateTokens.Streaming,
            Motion: false, MotionDetection: true, Zoom: 25,
            NightVision: CanonicalContracts.TriStateAutoTokens.Auto,
            PtzPreset: "driveway");

        var state = CanonicalDeviceStateReader.Read(BuildCameraDevice(camera));

        state.Should().NotBeNull("a persisted Camera canonical state must deserialise");
        state!.Device.Should().BeOfType<CanonicalContracts.CameraDevice>();
        state.TryGetEnum("camera.streamState", out var streamState).Should().BeTrue();
        streamState.Should().Be("streaming");
        state.TryGetToggle("camera.motionDetection", out var motionDetection).Should().BeTrue();
        motionDetection.Should().BeTrue();
        state.TryGetNumber("camera.zoom", out var zoom).Should().BeTrue();
        zoom.Should().Be(25);
        state.TryGetOpenEnum("camera.ptzPreset", out var preset).Should().BeTrue();
        preset.Should().Be("driveway");
        state.TryGetValue("camera.tilt", out _).Should().BeFalse("tilt was never reported, so it round-trips absent");
    }

    private static readonly JsonSerializerOptions SinkOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static LogicalDevice BuildCameraDevice(CanonicalContracts.CameraDevice canonical)
    {
        var source = new DeviceSource(Guid.NewGuid(), "cam-ext-1", "Camera", firmwareVersion: "1.0", Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Camera", canonical.FriendlyName, roomId: null, source, Now);
        var typedStateJson = JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), SinkOptions);
        var state = new DeviceCurrentState(source.Id, JsonDocument.Parse("{}"), Now, Now, typedStateJson);
        var nav = typeof(DeviceSource).GetProperty(nameof(DeviceSource.CurrentState), BindingFlags.Public | BindingFlags.Instance)!;
        nav.SetValue(source, state);
        return device;
    }

    [Fact]
    public void EvCharger_ReportedMembersResolveAndUnreportedOnesStayEmpty()
    {
        var charger = new CanonicalContracts.EvChargerDevice(
            Guid.NewGuid(), "charger-1", "Wallbox", Online: true, LastUpdateUtc: Now,
            State: "plugged_in_charging", ChargingEnabled: true, MaximumChargeCurrent: 16, SessionEnergy: 4200,
            SessionDuration: 1800, Power: 7400, Mode: "eco", Fault: "none");

        var descriptor = CanonicalAvailabilityDescriptor(
            DeviceType.EvCharger,
            ("evcharger.state", CapabilityKind.Enum),
            ("evcharger.chargingEnabled", CapabilityKind.Toggle),
            ("evcharger.maximumChargeCurrent", CapabilityKind.Number),
            ("evcharger.sessionEnergy", CapabilityKind.Number),
            ("evcharger.sessionDuration", CapabilityKind.Number),
            ("evcharger.power", CapabilityKind.Number),
            ("evcharger.mode", CapabilityKind.OpenEnum),
            ("evcharger.fault", CapabilityKind.Text),
            ("evcharger.stateOfCharge", CapabilityKind.Number));

        var map = CanonicalDeviceStateMap.Build(StateOf(charger), descriptor);

        map["evcharger.state"]!.Text.Should().Be("plugged_in_charging");
        map["evcharger.chargingEnabled"]!.Toggle.Should().BeTrue();
        map["evcharger.maximumChargeCurrent"]!.Number.Should().Be(16);
        map["evcharger.sessionEnergy"]!.Number.Should().Be(4200);
        map["evcharger.sessionDuration"]!.Number.Should().Be(1800);
        map["evcharger.power"]!.Number.Should().Be(7400);
        map["evcharger.mode"]!.Text.Should().Be("eco");
        map["evcharger.fault"]!.Text.Should().Be("none");
        map["evcharger.stateOfCharge"].Should().BeNull("the charger reports no vehicle charge");
    }

    [Fact]
    public void Camera_light_waterheater_boost_and_mediaplayer_power_resolve_their_reported_values()
    {
        var camera = new CanonicalContracts.CameraDevice(Guid.NewGuid(), "cam", "Cam", true, Now) { Light = true, LightBrightness = 70 };
        var heater = new CanonicalContracts.WaterHeaterDevice(Guid.NewGuid(), "wh", "Heater", true, Now, true) { Boost = true, BoostDuration = 3600 };
        var player = new CanonicalContracts.MediaPlayerDevice(Guid.NewGuid(), "tv", "TV", true, Now) { IsOn = true };

        var cameraMap = CanonicalDeviceStateMap.Build(StateOf(camera),
            CanonicalAvailabilityDescriptor(DeviceType.Camera, ("camera.light", CapabilityKind.Toggle), ("camera.lightBrightness", CapabilityKind.Number)));
        var heaterMap = CanonicalDeviceStateMap.Build(StateOf(heater),
            CanonicalAvailabilityDescriptor(DeviceType.WaterHeater, ("waterheater.boost", CapabilityKind.Toggle), ("waterheater.boostDuration", CapabilityKind.Number)));
        var playerMap = CanonicalDeviceStateMap.Build(StateOf(player),
            CanonicalAvailabilityDescriptor(DeviceType.MediaPlayer, ("mediaplayer.isOn", CapabilityKind.Toggle)));

        cameraMap["camera.light"]!.Toggle.Should().BeTrue();
        cameraMap["camera.lightBrightness"]!.Number.Should().Be(70);
        heaterMap["waterheater.boost"]!.Toggle.Should().BeTrue();
        heaterMap["waterheater.boostDuration"]!.Number.Should().Be(3600);
        playerMap["mediaplayer.isOn"]!.Toggle.Should().BeTrue();
    }

    [Fact]
    public void Members_a_device_does_not_report_resolve_to_nothing()
    {
        var camera = new CanonicalContracts.CameraDevice(Guid.NewGuid(), "cam", "Cam", true, Now);
        var player = new CanonicalContracts.MediaPlayerDevice(Guid.NewGuid(), "tv", "TV", true, Now);

        StateOf(camera).TryGetToggle("camera.light", out _).Should().BeFalse();
        StateOf(camera).TryGetNumber("camera.lightBrightness", out _).Should().BeFalse();
        StateOf(player).TryGetToggle("mediaplayer.isOn", out _).Should().BeFalse();
    }

    private static CapabilityAvailabilityDescriptor CanonicalAvailabilityDescriptor(
        DeviceType deviceType,
        params (string Key, CapabilityKind Kind)[] capabilities)
    {
        var entries = capabilities
            .Select(c => new CapabilityAvailability(c.Key, c.Kind, Controllable: true, Label: c.Key))
            .ToArray();
        return new CapabilityAvailabilityDescriptor(deviceType, entries);
    }
}
