using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Blueprints;
using Reeve.Application.Devices.Canonical;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.PluginAbstractions.Configuration;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Serialization;

public sealed class PersistedJsonFormatTests
{
    private const string Common = """
        "id":"11111111-2222-3333-4444-555555555555","sourceId":"src","friendlyName":"Name","online":true,"lastUpdateUtc":"2026-06-03T10:00:00+00:00"
        """;

    [Theory]
    [InlineData("Switch", typeof(CanonicalContracts.SwitchDevice))]
    [InlineData("Light", typeof(CanonicalContracts.LightDevice))]
    [InlineData("Outlet", typeof(CanonicalContracts.OutletDevice))]
    [InlineData("Sensor", typeof(CanonicalContracts.SensorDevice))]
    [InlineData("Climate", typeof(CanonicalContracts.ClimateDevice))]
    [InlineData("Cover", typeof(CanonicalContracts.CoverDevice))]
    [InlineData("Lock", typeof(CanonicalContracts.LockDevice))]
    [InlineData("Fan", typeof(CanonicalContracts.FanDevice))]
    [InlineData("SmokeCoDetector", typeof(CanonicalContracts.SmokeCoDetectorDevice))]
    [InlineData("GasDetector", typeof(CanonicalContracts.GasDetectorDevice))]
    [InlineData("Valve", typeof(CanonicalContracts.ValveDevice))]
    [InlineData("Coordinator", typeof(CanonicalContracts.CoordinatorDevice))]
    [InlineData("Siren", typeof(CanonicalContracts.SirenDevice))]
    [InlineData("Humidifier", typeof(CanonicalContracts.HumidifierDevice))]
    [InlineData("WaterHeater", typeof(CanonicalContracts.WaterHeaterDevice))]
    [InlineData("Vacuum", typeof(CanonicalContracts.VacuumDevice))]
    [InlineData("MediaPlayer", typeof(CanonicalContracts.MediaPlayerDevice))]
    [InlineData("AlarmControlPanel", typeof(CanonicalContracts.AlarmControlPanelDevice))]
    [InlineData("Camera", typeof(CanonicalContracts.CameraDevice))]
    [InlineData("SceneController", typeof(CanonicalContracts.SceneControllerDevice))]
    [InlineData("Chime", typeof(CanonicalContracts.ChimeDevice))]
    [InlineData("Appliance", typeof(CanonicalContracts.ApplianceDevice))]
    [InlineData("AirPurifier", typeof(CanonicalContracts.AirPurifierDevice))]
    [InlineData("EvCharger", typeof(CanonicalContracts.EvChargerDevice))]
    public void A_stored_typed_state_reads_as_the_device_its_type_names(string type, Type expected)
    {
        using var document = JsonDocument.Parse($$"""{"type":"{{type}}",{{Common}}}""");

        var state = CanonicalDeviceStateReader.ReadTypedState(document);

        state.Should().NotBeNull();
        state!.Device.Should().BeOfType(expected);
        state.Device.Id.Should().Be(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        state.Device.FriendlyName.Should().Be("Name");
        state.Device.Online.Should().BeTrue();
        state.Device.LastUpdateUtc.Should().Be(new DateTimeOffset(2026, 6, 3, 10, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void A_stored_typed_state_is_read_whatever_the_casing_of_its_names_and_with_numbers_in_strings()
    {
        using var document = JsonDocument.Parse("""{"TYPE":"sensor","Temperature":"21.5","humidity":47.5,"MotionDetected":true,"batteryLevel":"88"}""");

        var state = CanonicalDeviceStateReader.ReadTypedState(document);

        state.Should().NotBeNull();
        state!.Device.Should().BeOfType<CanonicalContracts.SensorDevice>();
        state.TryGetNumber("sensor.temperature", out var temperature).Should().BeTrue();
        temperature.Should().Be(21.5);
        state.TryGetNumber("sensor.batteryLevel", out var battery).Should().BeTrue();
        battery.Should().Be(88);
        state.TryGetToggle("sensor.motionDetected", out var motion).Should().BeTrue();
        motion.Should().BeTrue();
    }

    [Theory]
    [InlineData("""{"type":"Banana"}""")]
    [InlineData("""{"type":"Sensor","temperature":"warm"}""")]
    [InlineData("""{"type":"Sensor","temperature":[1]}""")]
    [InlineData("""[]""")]
    [InlineData("""null""")]
    public void A_stored_typed_state_that_names_no_device_or_does_not_fit_it_reads_as_none(string json)
    {
        using var document = JsonDocument.Parse(json);

        CanonicalDeviceStateReader.ReadTypedState(document).Should().BeNull();
    }

    [Fact]
    public void A_capability_descriptor_hashes_to_the_digest_of_its_canonical_json()
    {
        var descriptor = new CanonicalContracts.CapabilityAvailabilityDescriptor(CanonicalContracts.DeviceType.Switch,
        [
            new("switch.power", CanonicalContracts.CapabilityKind.Toggle, true, "Power"),
            new("switch.level", CanonicalContracts.CapabilityKind.Number, true, "Level", Unit: "%", Min: 0, Max: 100, Step: 1),
            new("switch.mode", CanonicalContracts.CapabilityKind.Enum, true, "Mode", ["b", "a"])
            {
                Options = [new CanonicalContracts.CapabilityOption("b"), new CanonicalContracts.CapabilityOption("a")],
            },
            new("switch.channels", CanonicalContracts.CapabilityKind.Channel, true, "Channels")
            {
                Channels = [new CanonicalContracts.ChannelDeclaration(2, "src", "Heater"), new CanonicalContracts.ChannelDeclaration(1, null, "Lamp", false)],
            },
        ]);

        CanonicalDescriptor.Hash(descriptor).Should().Be("3E7D2CE8B5745E9FB1F98DDC0D2CA314F11673C424B4EF78E592CBE3BF022ED6");
        CanonicalDescriptor.Hash(null).Should().Be("null");
    }

    [Fact]
    public void An_exposure_annotation_is_stored_in_camel_case_with_enum_names_in_camel_case()
    {
        var annotation = new ExposureAnnotation([
            new("switch.channels", 2, null, ExposureChange.Removed),
            new("outlet.channels", 1, 3, ExposureChange.ReIdentified),
            new(null, null, null, ExposureChange.ControllableAgain)], true);

        ExposureAnnotationJson.Serialize(annotation).Should().Be(
            """{"entries":[{"capabilityKey":"switch.channels","channelNumber":2,"newChannelNumber":null,"change":"removed"},{"capabilityKey":"outlet.channels","channelNumber":1,"newChannelNumber":3,"change":"reIdentified"},{"capabilityKey":null,"channelNumber":null,"newChannelNumber":null,"change":"controllableAgain"}],"warrantsAlert":true}""");
    }

    [Fact]
    public void An_exposure_annotation_is_read_with_names_in_any_casing_and_changes_as_names_or_numbers()
    {
        var read = ExposureAnnotationJson.Deserialize(
            """{"Entries":[{"CapabilityKey":"a","channelNumber":"2","change":"REMOVED"},{"change":4},{"change":"controllableAgain"}],"warrantsAlert":true}""");

        read.WarrantsAlert.Should().BeTrue();
        read.Entries.Should().Equal(
            new ExposureAnnotationEntry("a", 2, null, ExposureChange.Removed),
            new ExposureAnnotationEntry(null, null, null, ExposureChange.Added),
            new ExposureAnnotationEntry(null, null, null, ExposureChange.ControllableAgain));
    }

    [Theory]
    [InlineData("""{"entries":[{"change":"nonsense"}]}""")]
    [InlineData("""{"entries":[{"change":9}],"warrantsAlert":"x"}""")]
    [InlineData("[]")]
    [InlineData("null")]
    public void An_exposure_annotation_that_does_not_fit_reads_as_empty(string json)
    {
        ExposureAnnotationJson.Deserialize(json).Should().BeSameAs(ExposureAnnotation.Empty);
    }

    private static readonly ConfigFlowEndTarget Target = new(
        "flow-1", Guid.Parse("11111111-2222-3333-4444-555555555555"), "matter", true, Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "commission");

    [Fact]
    public void A_flow_end_envelope_is_written_with_camel_case_names_and_enum_names_as_declared()
    {
        var json = ConfigFlowEndRelay.Write(Target, ConfigFlowEndReason.TimedOut);

        json.Should().Be(
            """{"target":{"flowId":"flow-1","userId":"11111111-2222-3333-4444-555555555555","pluginTypeId":"matter","isActionFlow":true,"actionInstanceId":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee","actionId":"commission"},"reason":"TimedOut"}""");
        ConfigFlowEndRelay.Read(json).Should().Be((Target, ConfigFlowEndReason.TimedOut));
    }

    [Fact]
    public void A_flow_end_envelope_without_an_action_is_written_with_its_nulls()
    {
        var target = Target with { IsActionFlow = false, ActionInstanceId = null, ActionId = null };

        var json = ConfigFlowEndRelay.Write(target, ConfigFlowEndReason.Aborted);

        json.Should().Be(
            """{"target":{"flowId":"flow-1","userId":"11111111-2222-3333-4444-555555555555","pluginTypeId":"matter","isActionFlow":false,"actionInstanceId":null,"actionId":null},"reason":"Aborted"}""");
        ConfigFlowEndRelay.Read(json).Target.Should().Be(target);
    }

    [Fact]
    public void A_flow_end_envelope_is_read_with_names_in_any_casing_and_enums_as_names_or_numbers()
    {
        ConfigFlowEndRelay.Read("""{"TARGET":{"FlowId":"f","userid":"11111111-2222-3333-4444-555555555555","PLUGINTYPEID":"p","isActionFlow":false},"reason":"EXPIRED"}""")
            .Should().Be((new ConfigFlowEndTarget("f", Guid.Parse("11111111-2222-3333-4444-555555555555"), "p", false, null, null), ConfigFlowEndReason.Expired));
        ConfigFlowEndRelay.Read("""{"target":{"flowId":"f"},"reason":3}""").Reason.Should().Be(ConfigFlowEndReason.Failed);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"target":{},"reason":"Nonsense"}""")]
    [InlineData("""{"target":[],"reason":"Aborted"}""")]
    [InlineData("not json")]
    public void A_flow_end_envelope_that_does_not_fit_is_refused(string json)
    {
        var act = () => ConfigFlowEndRelay.Read(json);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_default_the_blueprint_declares_is_stored_as_the_json_value_a_client_would_send()
    {
        var definitions = new[]
        {
            Input("text", "hello \"you\"", new DeviceSelector()),
            Input("window", new TimeRangeValue("08:00", "09:00"), new TimeRangeSelector()),
            Input("flag", false, new BooleanSelector()),
            Input("count", 3.5, new NumberSelector()),
        };

        var merged = BlueprintDefaultBindings.Apply(new Dictionary<string, object?>(), definitions);

        Raw(merged["text"]).Should().Be("\"hello \\u0022you\\u0022\"");
        Raw(merged["window"]).Should().Be("""{"start":"08:00","end":"09:00"}""");
        Raw(merged["flag"]).Should().Be("false");
        Raw(merged["count"]).Should().Be("3.5");
    }

    [Fact]
    public void A_bound_value_is_written_into_a_workflow_as_its_json()
    {
        var definitions = new[] { Input("x", null, new DeviceSelector()) };
        var bindings = new Dictionary<string, object?>
        {
            ["x"] = new TimeRangeValue("08:00", "09:00"),
        };

        BlueprintPlaceholderResolver.Resolve("""{"a":"{{input.x}}"}""", bindings, definitions)
            .Should().Be("""{"a":{"start":"08:00","end":"09:00"}}""");

        foreach (var (value, json) in new (object, string)[]
                 {
                     (1.5m, "1.5"), ((short)3, "3"), ((byte)4, "4"), (7u, "7"), (8UL, "8"),
                     (Guid.Parse("11111111-2222-3333-4444-555555555555"), "\"11111111-2222-3333-4444-555555555555\""),
                     (new DateTimeOffset(2026, 6, 3, 10, 0, 0, TimeSpan.Zero), "\"2026-06-03T10:00:00+00:00\""),
                 })
        {
            BlueprintPlaceholderResolver.Resolve("""{"a":"{{input.x}}"}""", new Dictionary<string, object?> { ["x"] = value }, definitions)
                .Should().Be($$"""{"a":{{json}}}""");
        }
    }

    [Fact]
    public void A_bound_value_that_is_not_one_json_scalar_or_a_time_range_is_refused()
    {
        var definitions = new[] { Input("x", null, new DeviceSelector()) };

        var act = () => BlueprintPlaceholderResolver.Resolve(
            """{"a":"{{input.x}}"}""", new Dictionary<string, object?> { ["x"] = new List<int> { 1 } }, definitions);

        act.Should().Throw<NotSupportedException>();
    }

    private static BlueprintInputDefinition Input(string name, object? @default, SelectorBase selector) =>
        new() { Name = name, Label = name, Required = true, Default = @default, Selector = selector };

    private static string Raw(object? value) => value.Should().BeOfType<JsonElement>().Subject.GetRawText();
}
