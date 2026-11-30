using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Application.Tests.Automations;

public sealed class PropertyBindingCheckTests
{
    private readonly PropertyTargetDeviceTypesDouble devices = new();

    private static string Params(params object[] declared) => JsonSerializer.Serialize(declared);

    private static object Param(string name, string type, bool required = true) => new { name, displayName = name, type, isRequired = required };

    private static object Target(Guid deviceId, string key) => new { deviceId = deviceId.ToString("D"), key };

    private async Task<IReadOnlyList<(string Parameter, string Code)>> Judge(string? declared, object? bindings) =>
        [.. (await PropertyBindingCheck.JudgeAsync(
                declared, bindings is null ? null : JsonSerializer.Serialize(bindings), devices, CancellationToken.None))
            .Select(r => (r.Parameter, r.Refusal.Code))];

    [Fact]
    public async Task A_target_of_a_device_of_the_keys_type_giving_the_parameters_term_saves()
    {
        var lamp = devices.Add(DeviceType.Light);

        (await Judge(Params(Param("Lamp", "Property<Boolean>")), new { Lamp = Target(lamp, "light.isOn") })).Should().BeEmpty();
    }

    public static TheoryData<string> MalformedBindings => new()
    {
        "\"11111111-1111-1111-1111-111111111111:light.isOn\"",
        "{}",
        "{\"deviceId\":\"11111111-1111-1111-1111-111111111111\"}",
        "{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"key\":\"light.isOn\",\"channel\":1}",
        "{\"deviceId\":\"{11111111-1111-1111-1111-111111111111}\",\"key\":\"light.isOn\"}",
        "{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"key\":3}",
        "{\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"deviceId\":\"11111111-1111-1111-1111-111111111111\",\"key\":\"light.isOn\"}",
        "true",
    };

    [Theory]
    [MemberData(nameof(MalformedBindings))]
    public async Task A_binding_that_is_not_the_one_json_form_is_malformed(string binding)
    {
        var refused = await PropertyBindingCheck.JudgeAsync(
            Params(Param("Lamp", "Property<Boolean>")), $"{{\"Lamp\":{binding}}}", devices, CancellationToken.None);

        refused.Select(r => (r.Parameter, r.Refusal.Code)).Should().Equal(("Lamp", "property.target-malformed"));
    }

    [Fact]
    public async Task An_unknown_device_is_refused_at_the_automation_save()
    {
        var lamp = devices.Add(DeviceType.Unknown);

        (await Judge(Params(Param("Lamp", "Property<Boolean>")), new { Lamp = Target(lamp, "light.isOn") }))
            .Should().Equal(("Lamp", "device.type-unknown"));
    }

    [Fact]
    public async Task A_device_of_another_type_is_refused_as_not_in_its_catalogue()
    {
        var wall = devices.Add(DeviceType.Switch);

        (await Judge(Params(Param("Lamp", "Property<Boolean>")), new { Lamp = Target(wall, "light.isOn") }))
            .Should().Equal(("Lamp", "property.key-not-in-catalogue"));
    }

    [Fact]
    public async Task A_key_outside_the_catalogue_is_refused()
    {
        var lamp = devices.Add(DeviceType.Light);

        (await Judge(Params(Param("Lamp", "Property<Boolean>")), new { Lamp = Target(lamp, "light.color") }))
            .Should().Equal(("Lamp", "property.key-not-in-catalogue"));
    }

    [Fact]
    public async Task A_key_whose_term_is_not_the_parameters_is_a_type_mismatch()
    {
        var lamp = devices.Add(DeviceType.Light);

        (await Judge(Params(Param("Level", "Property<Number>")), new { Level = Target(lamp, "light.isOn") }))
            .Should().Equal(("Level", "property.type-mismatch"));
    }

    [Fact]
    public async Task A_device_that_does_not_exist_or_is_retired_passes()
    {
        (await Judge(Params(Param("Lamp", "Property<Boolean>")), new { Lamp = Target(Guid.NewGuid(), "light.isOn") }))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task A_parameter_left_unbound_or_null_is_not_checked_whether_required_or_not()
    {
        foreach (var required in new[] { true, false })
        {
            (await Judge(Params(Param("Lamp", "Property<Boolean>", required)), new { })).Should().BeEmpty();
            (await Judge(Params(Param("Lamp", "Property<Boolean>", required)), new { Lamp = (object?)null })).Should().BeEmpty();
            (await Judge(Params(Param("Lamp", "Property<Boolean>?", required)), new { Lamp = (object?)null })).Should().BeEmpty();
        }

        devices.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task Parameters_of_other_terms_are_not_checked_and_every_property_binding_is_read_at_once()
    {
        var lamp = devices.Add(DeviceType.Light);
        var vacuum = devices.Add(DeviceType.Vacuum);

        var refused = await Judge(
            Params(Param("Room", "String"), Param("Lamp", "Property<Boolean>"), Param("Areas", "Property<Collection<String>>")),
            new { Room = 3, Lamp = Target(lamp, "light.isOn"), Areas = Target(vacuum, "vacuum.selectedAreas") });

        refused.Should().BeEmpty();
        devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_workflow_without_a_published_parameter_list_checks_nothing()
    {
        (await Judge(null, new { Lamp = "anything" })).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_of_the_subtypes_type_saves()
    {
        var lamp = devices.Add(DeviceType.Light);

        (await Judge(Params(Param("Lamp", "LightDevice")), new { Lamp = lamp.ToString("D") })).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_of_another_type_is_a_mismatch_and_an_unknown_one_is_refused_at_save()
    {
        var wall = devices.Add(DeviceType.Switch);
        var fresh = devices.Add(DeviceType.Unknown);

        (await Judge(Params(Param("Lamp", "LightDevice"), Param("Other", "LightDevice")),
                new { Lamp = wall.ToString("D"), Other = fresh.ToString("D") }))
            .Should().BeEquivalentTo(new[] { ("Lamp", "device.type-mismatch"), ("Other", "device.type-unknown") });
    }

    [Fact]
    public async Task A_missing_retired_unbound_or_null_subtype_binding_passes()
    {
        (await Judge(Params(Param("Lamp", "LightDevice")), new { Lamp = Guid.NewGuid().ToString("D") })).Should().BeEmpty();
        (await Judge(Params(Param("Lamp", "LightDevice")), new { })).Should().BeEmpty();
        (await Judge(Params(Param("Lamp", "LightDevice?")), new { Lamp = (object?)null })).Should().BeEmpty();
    }

    [Fact]
    public async Task A_plain_device_parameter_is_not_checked_and_an_unreadable_subtype_binding_is_left_to_admission()
    {
        var wall = devices.Add(DeviceType.Switch);

        (await Judge(Params(Param("Any", "Device"), Param("Lamp", "LightDevice")),
                new { Any = wall.ToString("D"), Lamp = "not-an-id" })).Should().BeEmpty();
        devices.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_collection_of_subtype_devices_refuses_when_any_member_is_another_type()
    {
        var lamp = devices.Add(DeviceType.Light);
        var wall = devices.Add(DeviceType.Switch);

        (await Judge(Params(Param("Lamps", "Collection<LightDevice>")), new { Lamps = new[] { lamp.ToString("D"), wall.ToString("D") } }))
            .Should().Equal(("Lamps", "device.type-mismatch"));
    }

    [Fact]
    public async Task A_nested_collection_of_subtype_devices_refuses_when_a_member_at_any_depth_is_another_type()
    {
        var lamp = devices.Add(DeviceType.Light);
        var wall = devices.Add(DeviceType.Switch);

        (await Judge(Params(Param("Groups", "Collection<Collection<LightDevice>>")),
                new { Groups = new[] { new[] { lamp.ToString("D") }, new[] { wall.ToString("D") } } }))
            .Should().Equal(("Groups", "device.type-mismatch"));
    }

    [Fact]
    public async Task Property_and_subtype_bindings_are_judged_with_one_read_of_the_devices()
    {
        var lamp = devices.Add(DeviceType.Light);
        var wall = devices.Add(DeviceType.Switch);

        var refused = await Judge(Params(Param("Target", "Property<Boolean>"), Param("Lamp", "LightDevice")),
            new { Target = Target(lamp, "light.isOn"), Lamp = wall.ToString("D") });

        refused.Should().Equal(("Lamp", "device.type-mismatch"));
        devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_channel_binding_saves_for_a_member_of_its_channel_list_and_is_refused_otherwise()
    {
        var plug = devices.Add(DeviceType.Outlet);
        var lamp = devices.Add(DeviceType.Light);
        var declared = Params(Param("Plug", "OutletChannel"));

        (await Judge(declared, new { Plug = Target(plug, "outlet.channels[2].isOn") })).Should().BeEmpty();
        (await Judge(declared, new { Plug = Target(plug, "switch.channels[1].isOn") })).Should().Equal(("Plug", "property.key-not-in-catalogue"));
        (await Judge(declared, new { Plug = Target(plug, "outlet.backlight") })).Should().Equal(("Plug", "property.key-not-in-catalogue"));
        (await Judge(declared, new { Plug = Target(lamp, "light.brightness") })).Should().Equal(("Plug", "property.type-mismatch"));
    }

    [Fact]
    public async Task A_nullable_channel_binding_that_is_not_the_one_json_form_is_malformed_and_an_unbound_one_is_not_judged()
    {
        var declared = Params(Param("Plug", "SwitchChannel?"));

        (await Judge(declared, new { Plug = "11111111-1111-1111-1111-111111111111:switch.channels[1].isOn" }))
            .Should().Equal(("Plug", "property.target-malformed"));
        (await Judge(declared, new { Plug = (object?)null })).Should().BeEmpty();
        (await Judge(declared, new { })).Should().BeEmpty();
    }
}
