using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class AutomationInputReferenceReaderTests
{
    private static readonly Guid AutomationId = Guid.NewGuid();
    private static readonly Guid Lamp = Guid.NewGuid();
    private static readonly IReadOnlyDictionary<Guid, string> Types = new Dictionary<Guid, string> { [Lamp] = "Light" };

    private static object Node(string id, string type, object? configuration = null, Dictionary<string, object>? sub = null) =>
        new { id, blockTypeId = type, configuration, subCanvases = sub };

    private static object Edge(string from, string to, params (string Source, string Target)[] wires) =>
        new { id = $"{from}-{to}", sourceNodeId = from, targetNodeId = to, mappings = wires.ToDictionary(w => w.Target, w => new { type = "direct", sourceOutputName = w.Source }) };

    private static object Canvas0(object[] nodes, params object[] edges) => new { nodes, edges };

    private static string Json(object value) => JsonSerializer.Serialize(value);

    private static string Parameters(params (string Name, string Type)[] declared) =>
        Json(declared.Select(item => new { name = item.Name, displayName = item.Name, type = item.Type, isRequired = true }));

    private static string Values(params (string Name, string Value)[] values) =>
        Json(values.ToDictionary(item => item.Name, item => item.Value));

    private static IReadOnlyList<DeviceReference> Read(string values, string parameters, string? definition,
        IReadOnlyDictionary<Guid, string>? types = null) =>
        AutomationInputReferenceReader.Read(AutomationId, values, parameters, definition, types ?? Types);

    private static string LampSwitch(string block, string key) => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", block, new { CanonicalCapabilityKey = key })],
        Edge("in", "step", ("lamp", block == "SetDeviceState" ? "DeviceId" : "Device"))));

    private static DeviceModelFindingEvaluation Evaluate(IReadOnlyList<DeviceReference> references,
        DeviceRetirement? retired, params CapabilityAvailabilityDescriptor[] descriptors) =>
        DeviceModelRevalidator.EvaluateReferences(
            new DeviceModelScanInput(ScanSources.From(descriptors), new Dictionary<ChannelRenumberKey, int?>(), retired),
            references, RevalidationMode.Structural, ScanScope.Complete);

    [Fact]
    public void An_invalid_input_value_does_not_hide_a_valid_device_binding()
    {
        var values = "{\"lamp\":\"" + Lamp + "\",\"other\":\"\\uD800\"}";
        var parameters = Parameters(("lamp", "Device"), ("other", "Device"));
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("read", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.isOn" })],
            Edge("in", "read", ("lamp", "Device"))));

        Read(values, parameters, definition).Should().Contain(reference =>
            reference.DeviceId == Lamp && reference.Reference == "input:lamp" && reference.Kind == DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_lone_surrogate_property_name_does_not_hide_a_valid_device_binding()
    {
        var values = "{\"lamp\":\"" + Lamp + "\",\"\\uD800\":\"x\"}";
        Read(values, Parameters(("lamp", "Device"), ("other", "Device")), null)
            .Should().ContainSingle().Which.DeviceId.Should().Be(Lamp);
    }

    [Fact]
    public void A_lone_surrogate_input_value_is_ignored_while_the_workflow_walk_keeps_the_valid_binding()
    {
        var values = "{\"lamp\":\"" + Lamp + "\",\"other\":\"\\uD800\"}";
        Read(values, Parameters(("lamp", "Device"), ("other", "Device")), LampSwitch("GetDeviceBoolProperty", "light.isOn"))
            .Should().Contain(reference => reference.DeviceId == Lamp && reference.Kind == DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_bare_device_binding_names_the_device_and_the_key_its_block_reads()
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), LampSwitch("GetDeviceBoolProperty", "light.isOn"));

        references.Should().Contain(reference => reference.CapabilityKey == null && reference.Kind == DeviceReferenceKind.Device && reference.DeviceId == Lamp);
        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.isOn")
            .Which.Kind.Should().Be(DeviceReferenceKind.StateRead);
    }

    [Fact]
    public void A_retired_bound_device_raises_device_replaced_on_the_binding()
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), null);

        var evaluation = Evaluate(references, new DeviceRetirement(true));

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        evaluation.Findings[0].Reference.ObjectType.Should().Be("automation");
        evaluation.Findings[0].Reference.ObjectId.Should().Be(AutomationId);
    }

    [Fact]
    public void A_key_the_device_lost_raises_capability_missing_with_the_binding_reference()
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), LampSwitch("SetDeviceState", "light.brightness"));

        var evaluation = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Light, []));

        var finding = evaluation.Findings.Should().ContainSingle(item => item.Code == "device.capability.missing").Subject;
        finding.Reference.Reference.Should().Contain("lamp").And.Contain("light.brightness");
    }

    [Fact]
    public void A_write_through_one_block_is_not_downgraded_by_a_read_of_the_same_key()
    {
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("get", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.isOn" }),
                Node("set", "SetDeviceState", new { CanonicalCapabilityKey = "light.isOn" })],
            Edge("in", "get", ("lamp", "Device")), Edge("in", "set", ("lamp", "DeviceId"))));

        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), definition);

        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.isOn")
            .Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_key_the_automation_binds_to_the_key_port_replaces_the_configured_one()
    {
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("get", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("in", "get", ("lamp", "Device"), ("key", "CanonicalCapabilityKey"))));

        var references = Read(Values(("lamp", Lamp.ToString()), ("key", "light.isOn")), Parameters(("lamp", "Device"), ("key", "String")), definition);

        references.Where(reference => reference.CapabilityKey != null).Should().ContainSingle().Which.CapabilityKey.Should().Be("light.isOn");
    }

    [Fact]
    public void A_block_in_a_branch_is_read_through_the_container_port()
    {
        var branch = Canvas0(
            [Node("bin", "WorkflowInput"), Node("inner", "SetDeviceState", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("bin", "inner", ("Target", "DeviceId")));
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("if", "If", sub: new() { ["then"] = branch })],
            Edge("in", "if", ("lamp", "Target"))));

        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), definition);

        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.brightness")
            .Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    private static string Target(Guid device, string key) => Json(new { deviceId = device.ToString("D"), key });

    private static string Bound(params (string Name, string Json)[] values) =>
        "{" + string.Join(",", values.Select(value => JsonSerializer.Serialize(value.Name) + ":" + value.Json)) + "}";

    private static string Wired(string block) => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", block)], Edge("in", "step", ("cap", "Target"))));

    [Theory]
    [InlineData(null, DeviceReferenceKind.StateRead)]
    [InlineData("GetProperty", DeviceReferenceKind.StateRead)]
    [InlineData("WaitForProperty", DeviceReferenceKind.StateRead)]
    [InlineData("SetProperty", DeviceReferenceKind.Write)]
    public void A_property_binding_with_a_canonical_key_is_a_read_until_it_reaches_a_write(string? block, DeviceReferenceKind expected)
    {
        var references = Read(Bound(("cap", Target(Lamp, "light.isOn"))), Parameters(("cap", "Property<Boolean>")), block is null ? null : Wired(block));

        var reference = references.Should().ContainSingle().Subject;
        reference.Reference.Should().Be("input:cap:light.isOn");
        reference.CapabilityKey.Should().Be("light.isOn");
        reference.Kind.Should().Be(expected);
    }

    [Fact]
    public void A_nullable_property_parameter_binds_as_the_property_does()
    {
        Read(Bound(("cap", Target(Lamp, "light.brightness"))), Parameters(("cap", "Property<Number>?")), Wired("SetProperty"))
            .Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_property_binding_to_a_gang_of_a_multi_gang_device_is_a_keyed_reference_to_that_gang()
    {
        var outlet = Guid.NewGuid();
        var types = new Dictionary<Guid, string> { [outlet] = "Outlet" };
        const string gang = "outlet.channels[2].isOn";

        var references = Read(Bound(("cap", Target(outlet, gang))), Parameters(("cap", "Property<Boolean>")), null, types);

        var reference = references.Should().ContainSingle().Subject;
        reference.DeviceId.Should().Be(outlet);
        reference.CapabilityKey.Should().Be(gang);
        reference.Kind.Should().Be(DeviceReferenceKind.StateRead);
    }

    [Theory]
    [InlineData("state_l1")]
    [InlineData("")]
    [InlineData("climate.mode")]
    public void A_property_binding_without_a_canonical_key_of_its_device_is_scanned_as_the_device_only(string key)
    {
        var references = Read(Bound(("cap", Target(Lamp, key))), Parameters(("cap", "Property<Boolean>")), Wired("SetProperty"));

        var reference = references.Should().ContainSingle().Subject;
        reference.Kind.Should().Be(DeviceReferenceKind.Device);
        reference.CapabilityKey.Should().BeNull();
        reference.DeviceId.Should().Be(Lamp);
        reference.Reference.Should().Be("input:cap");
    }

    [Fact]
    public void A_property_binding_to_a_device_that_no_longer_exists_keeps_the_device_reference()
    {
        var references = Read(Bound(("cap", Target(Lamp, "light.isOn"))), Parameters(("cap", "Property<Boolean>")), null, new Dictionary<Guid, string>());

        references.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Theory]
    [InlineData("light.isOn")]
    [InlineData("state_l1")]
    public void A_retired_device_raises_device_replaced_on_a_property_binding(string key)
    {
        var references = Read(Bound(("cap", Target(Lamp, key))), Parameters(("cap", "Property<Boolean>")), null);

        var evaluation = Evaluate(references, new DeviceRetirement(true));

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        RetiredDeviceReferences.Keeps(references[0]).Should().BeTrue();
    }

    [Fact]
    public void A_key_the_bound_device_lost_raises_capability_missing_on_the_property_binding()
    {
        var references = Read(Bound(("cap", Target(Lamp, "light.brightness"))), Parameters(("cap", "Property<Number>")), Wired("GetProperty"));

        var finding = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Light, [])).Findings
            .Should().ContainSingle().Subject;
        finding.Code.Should().Be("device.capability.missing");
        finding.Reference.Reference.Should().Be("input:cap:light.brightness");
    }

    [Theory]
    [InlineData("\"{0}:light.isOn\"")]
    [InlineData("{{\"deviceId\":\"{0}\"}}")]
    [InlineData("{{\"deviceId\":\"{0}\",\"key\":\"light.isOn\",\"channel\":1}}")]
    [InlineData("{{\"deviceId\":\"{0}\",\"key\":7}}")]
    [InlineData("{{}}")]
    public void A_property_binding_its_reader_refuses_references_nothing(string format)
    {
        Read(Bound(("cap", string.Format(format, Lamp))), Parameters(("cap", "Property<Boolean>")), Wired("SetProperty")).Should().BeEmpty();
    }

    [Fact]
    public void A_retired_capability_parameter_is_no_longer_read()
    {
        Read(Values(("cap", $"{Lamp}:light.isOn")), Parameters(("cap", "DeviceCapability")), null).Should().BeEmpty();
    }

    [Fact]
    public void Parameter_names_and_types_are_read_whatever_the_case_of_their_properties()
    {
        var parameters = Json(new[] { new Dictionary<string, object> { ["Name"] = "lamp", ["Type"] = "Device" } });

        Read(Values(("lamp", Lamp.ToString())), parameters, null).Should().ContainSingle().Which.DeviceId.Should().Be(Lamp);
    }

    [Fact]
    public void A_parameter_name_holding_the_separator_does_not_imitate_a_key_reference()
    {
        var other = Guid.NewGuid();
        var types = new Dictionary<Guid, string> { [Lamp] = "Light", [other] = "Light" };
        var parameters = Parameters(("x", "Device"), ("x:light.isOn", "Device"));
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.isOn" })],
            Edge("in", "step", ("x", "Device"))));

        var references = Read(Values(("x", Lamp.ToString()), ("x:light.isOn", other.ToString())), parameters, definition, types);

        references.Should().HaveCount(3);
        references.Select(reference => reference.Reference).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_read_after_a_write_of_one_key_does_not_downgrade_it()
    {
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("set", "SetDeviceState", new { CanonicalCapabilityKey = "light.isOn" }),
                Node("get", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.isOn" })],
            Edge("in", "set", ("lamp", "DeviceId")), Edge("in", "get", ("lamp", "Device"))));

        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), definition);

        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.isOn")
            .Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void Two_device_inputs_each_keep_the_keys_of_the_blocks_they_reach()
    {
        var other = Guid.NewGuid();
        var types = new Dictionary<Guid, string> { [Lamp] = "Light", [other] = "Light" };
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("get", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.isOn" }),
                Node("set", "SetDeviceState", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("in", "get", ("lamp", "Device")), Edge("in", "set", ("spare", "DeviceId"))));

        var references = Read(Values(("lamp", Lamp.ToString()), ("spare", other.ToString())),
            Parameters(("lamp", "Device"), ("spare", "Device")), definition, types);

        references.Where(reference => reference.CapabilityKey != null)
            .Select(reference => (reference.DeviceId, reference.CapabilityKey, reference.Kind)).Should().BeEquivalentTo(
            [(Lamp, "light.isOn", DeviceReferenceKind.StateRead), (other, "light.brightness", DeviceReferenceKind.Write)]);
    }

    [Fact]
    public void A_key_bound_to_one_block_does_not_replace_the_key_configured_on_another()
    {
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("bound", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.brightness" }),
                Node("plain", "GetDeviceBoolProperty", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("in", "bound", ("lamp", "Device"), ("key", "CanonicalCapabilityKey")), Edge("in", "plain", ("lamp", "Device"))));

        var references = Read(Values(("lamp", Lamp.ToString()), ("key", "light.isOn")), Parameters(("lamp", "Device"), ("key", "String")), definition);

        references.Where(reference => reference.CapabilityKey != null).Select(reference => reference.CapabilityKey)
            .Should().BeEquivalentTo("light.isOn", "light.brightness");
    }

    [Fact]
    public void A_vendor_key_on_a_reached_block_adds_no_key_reference()
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), LampSwitch("GetDeviceBoolProperty", "state_l1"));

        references.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"lamp\":5}")]
    [InlineData("{\"lamp\":\"not-a-guid\"}")]
    public void Values_that_do_not_read_bind_nothing(string values)
    {
        Read(values, Parameters(("lamp", "Device")), null).Should().BeEmpty();
    }

    [Fact]
    public void A_value_the_current_version_does_not_declare_is_not_a_binding()
    {
        Read(Values(("lamp", Lamp.ToString())), Parameters(("other", "Device")), null).Should().BeEmpty();
        Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "String")), null).Should().BeEmpty();
    }

    [Fact]
    public void A_device_that_no_longer_exists_keeps_only_the_device_reference()
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), LampSwitch("GetDeviceBoolProperty", "light.isOn"),
            new Dictionary<Guid, string>());

        references.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Theory]
    [InlineData("GetCameraMediaUrl")]
    [InlineData("SendCameraNotification")]
    public void An_input_wired_into_a_camera_blocks_device_port_yields_only_the_device_reference(string block)
    {
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("cam", block, new { CanonicalCapabilityKey = "light.isOn" })],
            Edge("in", "cam", ("lamp", "Device"))));

        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), definition);

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.Kind == DeviceReferenceKind.Device && reference.CapabilityKey == null && reference.DeviceId == Lamp);
    }

    [Fact]
    public void An_input_wired_into_a_hue_blocks_light_port_names_the_light_and_writes_its_colour()
    {
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("hue", "AdjustHue")],
            Edge("in", "hue", ("lamp", "Light"))));

        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "LightDevice")), definition);

        references.Should().Contain(reference => reference.CapabilityKey == null && reference.Kind == DeviceReferenceKind.Device && reference.DeviceId == Lamp);
        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.color")
            .Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    private static readonly Guid Callee = Guid.Parse("dddddddd-0000-0000-0000-000000000001");

    private static string Handing(string toInput = "Target") => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Callee.ToString() })], Edge("in", "go", ("lamp", toInput))));

    private static Func<Guid, WorkflowVersionView?> Callees(string definition) =>
        id => id == Callee ? WorkflowVersionView.Read(Callee, definition) : null;

    private static IReadOnlyList<DeviceReference> ReadThrough(string values, string parameters, string definition, string callee) =>
        AutomationInputReferenceReader.Read(AutomationId, values, parameters, definition, Types, Callees(callee));

    [Fact]
    public void An_input_passed_on_to_a_sub_workflow_resolves_the_key_the_child_sets_on_the_binding()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("in", "step", ("Target", "DeviceId"))));

        var references = ReadThrough(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), Handing(), child);

        references.Select(reference => reference.Reference).Should().BeEquivalentTo(["input:lamp", "input:lamp:light.brightness"]);
        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.brightness").Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void An_input_passed_on_is_not_followed_without_a_current_version_of_the_child()
    {
        var references = AutomationInputReferenceReader.Read(AutomationId, Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")),
            Handing(), Types, _ => null);

        references.Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Device);
    }

    [Fact]
    public void An_input_passed_on_beyond_the_engines_call_depth_is_not_followed()
    {
        var selfCalling = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Callee.ToString() }), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("in", "go", ("Target", "Target")), Edge("in", "step", ("Target", "DeviceId"))));

        var references = ReadThrough(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), Handing(), selfCalling);

        references.Select(reference => reference.Reference).Should().BeEquivalentTo(["input:lamp", "input:lamp:light.brightness"]);
    }

    [Fact]
    public void A_property_binding_passed_on_to_a_block_that_writes_is_a_write()
    {
        var child = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetProperty")],
            Edge("in", "step", ("Target", "Target"))));

        var references = ReadThrough(Bound(("lamp", Target(Lamp, "light.isOn"))), Parameters(("lamp", "Property<Boolean>")), Handing(), child);

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.Reference == "input:lamp:light.isOn" && reference.Kind == DeviceReferenceKind.Write);
    }

    private static Func<Guid, WorkflowVersionView?> Chain(int length, string last)
    {
        var views = new Dictionary<Guid, WorkflowVersionView?>();
        for (var i = 1; i <= length; i++)
        {
            var next = new Guid(i + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 3]);
            var id = new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 3]);
            views[id] = WorkflowVersionView.Read(id, i == length ? last : Json(Canvas0(
                [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = next.ToString() })], Edge("in", "go", ("Target", "Target")))));
        }
        return id => views.GetValueOrDefault(id);
    }

    private static string FirstOfChain() => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = new Guid(1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 3]).ToString() })],
        Edge("in", "go", ("lamp", "Target"))));

    private static readonly string BrightnessSet = Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = "light.brightness" })],
        Edge("in", "step", ("Target", "DeviceId"))));

    [Fact]
    public void A_block_in_the_workflow_at_the_engines_call_depth_is_reached_through_the_pass_on_and_one_below_it_is_not()
    {
        var depth = ReeveWorkflow.Core.Execution.WorkflowRunAdmission.MaxWorkflowCallDepth;
        IReadOnlyList<DeviceReference> Through(int length) => AutomationInputReferenceReader.Read(AutomationId,
            Values(("lamp", Lamp.ToString())), Parameters(("lamp", "Device")), FirstOfChain(), Types, Chain(length, BrightnessSet));

        Through(depth).Should().Contain(reference => reference.CapabilityKey == "light.brightness");
        Through(depth + 1).Should().NotContain(reference => reference.CapabilityKey == "light.brightness");
    }

    private static string ConfiguredDeviceBoundKey(string key = "key") => Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString(), CanonicalCapabilityKey = "light.brightness" })],
        Edge("in", "step", (key, "CanonicalCapabilityKey"))));

    private static string CallsWithLiteralDevice(string keyInput = "key", object? configuration = null)
    {
        var node = configuration ?? new { WorkflowId = Callee.ToString(), Target = Lamp.ToString() };
        return Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", node)], Edge("in", "go", (keyInput, "Channel"))));
    }

    private static readonly string TargetAndChannel = Json(Canvas0(
        [Node("in", "WorkflowInput"), Node("step", "SetDeviceState")],
        Edge("in", "step", ("Target", "DeviceId"), ("Channel", "CanonicalCapabilityKey"))));

    [Fact]
    public void A_bound_key_on_a_block_whose_device_the_workflow_configures_is_the_automations_reference()
    {
        var references = Read(Values(("key", "light.isOn")), Parameters(("key", "String")), ConfiguredDeviceBoundKey());

        var reference = references.Should().ContainSingle().Subject;
        reference.Reference.Should().Be("input:key:light.isOn");
        reference.DeviceId.Should().Be(Lamp);
        reference.ObjectType.Should().Be("automation");
        reference.Kind.Should().Be(DeviceReferenceKind.Write);
    }

    [Fact]
    public void A_bound_key_the_device_lost_raises_capability_missing_on_the_automation()
    {
        var references = Read(Values(("key", "light.isOn")), Parameters(("key", "String")), ConfiguredDeviceBoundKey());

        var finding = Evaluate(references, null, new CapabilityAvailabilityDescriptor(DeviceType.Light, [])).Findings.Should().ContainSingle().Subject;

        finding.Code.Should().Be("device.capability.missing");
        finding.Reference.ObjectId.Should().Be(AutomationId);
    }

    [Fact]
    public void A_bound_key_on_the_workflows_device_adds_no_device_only_reference()
    {
        Read(Values(("key", "light.isOn")), Parameters(("key", "String")), ConfiguredDeviceBoundKey())
            .Should().NotContain(reference => reference.Kind == DeviceReferenceKind.Device);
    }

    [Fact]
    public void A_bound_key_that_is_not_canonical_for_the_workflows_device_references_nothing()
    {
        Read(Values(("key", "vendor.raw")), Parameters(("key", "String")), ConfiguredDeviceBoundKey()).Should().BeEmpty();
    }

    [Fact]
    public void A_key_bound_to_a_parameter_the_workflow_does_not_wire_references_nothing()
    {
        Read(Values(("key", "light.isOn")), Parameters(("key", "String")), ConfiguredDeviceBoundKey("other")).Should().BeEmpty();
    }

    [Fact]
    public void A_bound_key_with_a_device_a_sub_workflow_call_passes_as_a_literal_is_the_automations_reference()
    {
        var references = ReadThrough(Values(("key", "light.isOn")), Parameters(("key", "String")), CallsWithLiteralDevice(), TargetAndChannel);

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.Reference == "input:key:light.isOn" && reference.DeviceId == Lamp && reference.ObjectId == AutomationId);
    }

    [Fact]
    public void A_bound_key_with_a_device_the_called_workflow_configures_is_the_automations_reference()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString() })],
            Edge("in", "step", ("Channel", "CanonicalCapabilityKey"))));

        var references = ReadThrough(Values(("key", "light.isOn")), Parameters(("key", "String")), CallsWithLiteralDevice(configuration: new { WorkflowId = Callee.ToString() }), child);

        references.Should().ContainSingle().Which.Reference.Should().Be("input:key:light.isOn");
    }

    [Fact]
    public void A_bound_key_is_a_read_when_the_block_it_reaches_reads()
    {
        var child = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "GetDeviceBoolProperty", new { Device = Lamp.ToString() })],
            Edge("in", "step", ("Channel", "CanonicalCapabilityKey"))));

        ReadThrough(Values(("key", "light.isOn")), Parameters(("key", "String")), CallsWithLiteralDevice(configuration: new { WorkflowId = Callee.ToString() }), child)
            .Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.StateRead);
    }

    [Fact]
    public void A_bound_device_and_a_bound_key_name_the_device_and_the_key_under_the_devices_parameter()
    {
        var other = Guid.NewGuid();
        var types = new Dictionary<Guid, string> { [Lamp] = "Light", [other] = "Light" };
        var definition = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = other.ToString() })],
            Edge("in", "step", ("lamp", "DeviceId"), ("key", "CanonicalCapabilityKey"))));

        var references = Read(Values(("lamp", Lamp.ToString()), ("key", "light.isOn")), Parameters(("lamp", "Device"), ("key", "String")), definition, types);

        references.Select(reference => reference.Reference).Should().BeEquivalentTo(["input:lamp", "input:lamp:light.isOn"]);
        references.Should().NotBeEmpty().And.OnlyContain(reference => reference.DeviceId == Lamp);
    }

    [Fact]
    public void A_wired_bound_key_wins_over_a_key_the_call_configures_for_the_same_input()
    {
        var call = CallsWithLiteralDevice(configuration: new { WorkflowId = Callee.ToString(), Target = Lamp.ToString(), Channel = "light.brightness" });

        var references = ReadThrough(Values(("key", "light.isOn")), Parameters(("key", "String")), call, TargetAndChannel);

        references.Should().ContainSingle().Which.CapabilityKey.Should().Be("light.isOn");
    }

    [Fact]
    public void A_bound_key_reaches_the_device_through_a_pass_on_chain_to_the_engines_call_depth_and_not_below_it()
    {
        var depth = ReeveWorkflow.Core.Execution.WorkflowRunAdmission.MaxWorkflowCallDepth;
        Func<Guid, WorkflowVersionView?> KeyChain(int length)
        {
            var views = new Dictionary<Guid, WorkflowVersionView?>();
            for (var i = 1; i <= length; i++)
            {
                var id = new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 4]);
                var next = new Guid(i + 1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 4]);
                views[id] = WorkflowVersionView.Read(id, i == length
                    ? Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString() })], Edge("in", "step", ("Channel", "CanonicalCapabilityKey"))))
                    : Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = next.ToString() })], Edge("in", "go", ("Channel", "Channel")))));
            }
            return id => views.GetValueOrDefault(id);
        }

        var first = Json(Canvas0([Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = new Guid(1, 0, 0, [0, 0, 0, 0, 0, 0, 0, 4]).ToString() })],
            Edge("in", "go", ("key", "Channel"))));
        IReadOnlyList<DeviceReference> Through(int length) => AutomationInputReferenceReader.Read(AutomationId,
            Values(("key", "light.isOn")), Parameters(("key", "String")), first, Types, KeyChain(length));

        Through(depth).Should().ContainSingle();
        Through(depth + 1).Should().BeEmpty();
    }

    [Fact]
    public void A_bound_key_that_the_workflow_hands_to_a_cycle_ends()
    {
        var selfCalling = Json(Canvas0(
            [Node("in", "WorkflowInput"), Node("go", "SubWorkflow", new { WorkflowId = Callee.ToString() }), Node("step", "SetDeviceState", new { DeviceId = Lamp.ToString() })],
            Edge("in", "go", ("Channel", "Channel")), Edge("in", "step", ("Channel", "CanonicalCapabilityKey"))));

        ReadThrough(Values(("key", "light.isOn")), Parameters(("key", "String")), CallsWithLiteralDevice(configuration: new { WorkflowId = Callee.ToString() }), selfCalling)
            .Should().ContainSingle();
    }

    [Fact]
    public void A_property_binding_is_not_a_key_for_another_block()
    {
        var references = Read(Bound(("cap", Target(Lamp, "light.isOn"))), Parameters(("cap", "Property<Boolean>")), ConfiguredDeviceBoundKey("cap"));

        references.Should().ContainSingle().Which.Reference.Should().Be("input:cap:light.isOn");
    }

    [Fact]
    public void A_string_binding_that_holds_a_device_id_is_never_a_device()
    {
        var definition = Json(Canvas0([Node("in", "WorkflowInput"), Node("step", "SetDeviceState", new { CanonicalCapabilityKey = "light.brightness" })],
            Edge("in", "step", ("text", "DeviceId"))));

        Read(Values(("text", Lamp.ToString())), Parameters(("text", "String")), definition).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("LightDevice")]
    [InlineData("LightDevice?")]
    [InlineData("SmokeCoDetectorDevice")]
    public void A_device_or_subtype_parameter_binding_is_read_as_a_device_binding_with_the_key_its_block_reads(string type)
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", type)), LampSwitch("GetDeviceBoolProperty", "light.isOn"));

        references.Should().Contain(reference => reference.CapabilityKey == null && reference.Kind == DeviceReferenceKind.Device && reference.DeviceId == Lamp);
        references.Should().ContainSingle(reference => reference.CapabilityKey == "light.isOn")
            .Which.Kind.Should().Be(DeviceReferenceKind.StateRead);
    }

    [Theory]
    [InlineData("UnknownDevice")]
    [InlineData("FooDevice")]
    [InlineData("1Device")]
    [InlineData("lightdevice")]
    [InlineData("device")]
    [InlineData("Device??")]
    [InlineData("LightDevice??")]
    [InlineData("Collection<LightDevice>")]
    [InlineData("String")]
    public void A_parameter_whose_type_is_no_device_term_names_no_device(string type)
    {
        Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", type)), LampSwitch("GetDeviceBoolProperty", "light.isOn"))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_retired_device_bound_to_a_subtype_parameter_raises_device_replaced_on_the_binding()
    {
        var references = Read(Values(("lamp", Lamp.ToString())), Parameters(("lamp", "LightDevice")), null);

        var evaluation = Evaluate(references, new DeviceRetirement(true));

        evaluation.Findings.Should().ContainSingle().Which.Code.Should().Be("device.replaced");
        evaluation.Findings[0].Reference.Reference.Should().Be("input:lamp");
    }

    [Theory]
    [InlineData("OutletChannel", "outlet.channels[2].isOn", DeviceReferenceKind.StateRead)]
    [InlineData("SwitchChannel?", "switch.channels[1].isOn", DeviceReferenceKind.StateRead)]
    public void A_channel_binding_is_a_keyed_reference_to_that_channel_as_a_property_binding_is(string term, string key, DeviceReferenceKind kind)
    {
        var types = new Dictionary<Guid, string> { [Lamp] = key.StartsWith("outlet", StringComparison.Ordinal) ? "Outlet" : "Switch" };

        var references = Read(Bound(("plug", Target(Lamp, key))), Parameters(("plug", term)), null, types);

        var reference = references.Should().ContainSingle().Subject;
        reference.DeviceId.Should().Be(Lamp);
        reference.CapabilityKey.Should().Be(key);
        reference.Reference.Should().Be($"input:plug:{key}");
        reference.Kind.Should().Be(kind);
    }

    [Fact]
    public void A_channel_binding_that_reaches_a_write_is_a_write()
    {
        Read(Bound(("cap", Target(Lamp, "outlet.channels[1].isOn"))), Parameters(("cap", "OutletChannel")), Wired("SetProperty"),
                new Dictionary<Guid, string> { [Lamp] = "Outlet" })
            .Should().ContainSingle().Which.Kind.Should().Be(DeviceReferenceKind.Write);
    }
}
