using Reeve.Contracts.Household;
using Reeve.Contracts.Devices;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Seams;

public sealed class ReeveWorkflowStartArgumentValidatorTests : IDisposable
{
    private readonly PropertyTargetDeviceTypesDouble _devices = new();
    private readonly ServiceProvider _services;
    private readonly ReeveWorkflowStartArgumentValidator _validator;

    public ReeveWorkflowStartArgumentValidatorTests()
    {
        _services = new ServiceCollection().AddSingleton<IPropertyTargetDeviceTypes>(_devices).BuildServiceProvider();
        _validator = new ReeveWorkflowStartArgumentValidator(_services.GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose() => _services.Dispose();

    private Task<IReadOnlyList<WorkflowValidationFinding>> Validate(params WorkflowStartArgument[] arguments) =>
        _validator.ValidateAsync(
            new WorkflowStartArgumentsRequest(new WorkflowStartRequest(Guid.NewGuid(), Guid.NewGuid(), WorkflowStartKind.Manual), arguments),
            CancellationToken.None).AsTask();

    [Fact]
    public async Task A_target_of_a_device_of_its_keys_type_and_term_is_admitted()
    {
        var lamp = _devices.Add(DeviceType.Light);

        (await Validate(new WorkflowStartArgument("Lamp", "Property<Boolean>", new PropertyRef(lamp, "light.isOn")))).Should().BeEmpty();
    }

    [Fact]
    public async Task An_unknown_or_missing_device_is_admitted()
    {
        var unknown = _devices.Add(DeviceType.Unknown);

        (await Validate(
            new WorkflowStartArgument("Lamp", "Property<Boolean>", new PropertyRef(unknown, "light.isOn")),
            new WorkflowStartArgument("Gone", "Property<Boolean>", new PropertyRef(Guid.NewGuid(), "light.isOn")))).Should().BeEmpty();
    }

    [Fact]
    public async Task Each_refusal_names_its_parameter_and_the_devices_are_read_once()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(
            new WorkflowStartArgument("Wall", "Property<Boolean>", new PropertyRef(wall, "light.isOn")),
            new WorkflowStartArgument("Level", "Property<Number>?", new PropertyRef(lamp, "light.isOn")),
            new WorkflowStartArgument("Vendor", "Property<String>", new PropertyRef(lamp, "tuya.dp1")));

        findings.Select(f => (f.Parameter, f.Code)).Should().BeEquivalentTo(new[]
        {
            ("Wall", "property.key-not-in-catalogue"),
            ("Level", "property.type-mismatch"),
            ("Vendor", "property.key-not-in-catalogue"),
        });
        _devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_null_argument_of_a_nullable_term_and_arguments_of_other_terms_read_no_device()
    {
        (await Validate(
            new WorkflowStartArgument("Lamp", "Property<Boolean>?", null),
            new WorkflowStartArgument("Device", "Device", new DeviceRef(Guid.NewGuid())),
            new WorkflowStartArgument("Room", "Room", new RoomRef(Guid.NewGuid())),
            new WorkflowStartArgument("Maybe", "LightDevice?", null))).Should().BeEmpty();
        _devices.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task A_property_argument_that_is_not_a_property_ref_is_a_fault()
    {
        var act = () => Validate(new WorkflowStartArgument("Lamp", "Property<Boolean>", "lamp:light.isOn"));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static WorkflowStartArgument Device(string parameter, string term, Guid id) => new(parameter, term, new DeviceRef(id));

    [Fact]
    public async Task A_device_of_the_subtypes_type_is_admitted()
    {
        var lamp = _devices.Add(DeviceType.Light);

        (await Validate(Device("Lamp", "LightDevice", lamp), Device("Maybe", "LightDevice?", lamp))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_of_another_concrete_type_refuses_the_start_naming_the_parameter()
    {
        var wall = _devices.Add(DeviceType.Switch);
        var lamp = _devices.Add(DeviceType.Light);

        var findings = await Validate(Device("Lamp", "LightDevice", wall), Device("Wall", "SwitchDevice", wall), Device("Other", "LightDevice", lamp));

        findings.Select(f => (f.Parameter, f.Code)).Should().Equal(("Lamp", "device.type-mismatch"));
        _devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_missing_or_unknown_device_passes_a_subtype_argument()
    {
        var unknown = _devices.Add(DeviceType.Unknown);

        (await Validate(Device("Fresh", "LightDevice", unknown), Device("Gone", "LightDevice", Guid.NewGuid()))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_collection_of_subtype_devices_refuses_the_start_when_a_member_is_another_type()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(new WorkflowStartArgument("Lamps", "Collection<LightDevice>",
            new List<DeviceRef> { new(lamp), new(wall) }));

        findings.Select(f => (f.Parameter, f.Code)).Should().Equal(("Lamps", "device.type-mismatch"));
    }

    [Fact]
    public async Task A_nested_collection_of_subtype_devices_refuses_the_start_when_a_member_at_any_depth_is_another_type()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(
            new WorkflowStartArgument("Groups", "Collection<Collection<LightDevice>>",
                new List<List<DeviceRef?>> { new() { new(lamp) }, new() { null, new(wall) } }),
            new WorkflowStartArgument("Clean", "Collection<Collection<LightDevice>>",
                new List<List<DeviceRef?>> { new() { new(lamp) } }));

        findings.Select(f => (f.Parameter, f.Code)).Should().Equal(("Groups", "device.type-mismatch"));
    }

    [Fact]
    public async Task Property_and_subtype_arguments_are_judged_with_one_read_of_the_devices()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(
            new WorkflowStartArgument("Target", "Property<Boolean>", new PropertyRef(lamp, "light.isOn")),
            Device("Lamp", "LightDevice", wall));

        findings.Select(f => (f.Parameter, f.Code)).Should().Equal(("Lamp", "device.type-mismatch"));
        _devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_subtype_argument_that_is_not_a_device_value_is_a_fault()
    {
        var act = () => Validate(new WorkflowStartArgument("Lamp", "LightDevice", Guid.NewGuid().ToString("D")));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_channel_argument_is_admitted_for_a_member_of_its_list_and_refused_otherwise_naming_its_parameter()
    {
        var plug = _devices.Add(DeviceType.Outlet);

        (await Validate(new WorkflowStartArgument("Plug", "OutletChannel", new PropertyRef(plug, "outlet.channels[1].isOn")),
            new WorkflowStartArgument("Maybe", "SwitchChannel?", null))).Should().BeEmpty();

        var wall = _devices.Add(DeviceType.Switch);
        var lamp = _devices.Add(DeviceType.Light);

        var findings = await Validate(
            new WorkflowStartArgument("Wrong", "OutletChannel", new PropertyRef(wall, "switch.channels[1].isOn")),
            new WorkflowStartArgument("Level", "SwitchChannel", new PropertyRef(lamp, "light.brightness")));

        findings.Select(f => (f.Parameter, f.Code)).Should().BeEquivalentTo(new[]
        {
            ("Wrong", "property.key-not-in-catalogue"),
            ("Level", "property.type-mismatch"),
        });
    }
}
