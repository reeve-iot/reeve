using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Seams;

public sealed class ReeveWorkflowNodeValidatorTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private readonly ServiceProvider _services;
    private readonly ReeveWorkflowNodeValidator _validator;
    private readonly PropertyTargetDeviceTypesDouble _devices = new();

    public ReeveWorkflowNodeValidatorTests()
    {
        var database = Guid.NewGuid().ToString("N");
        _services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database))
            .AddSingleton<IPropertyTargetDeviceTypes>(_devices)
            .BuildServiceProvider();
        _validator = new ReeveWorkflowNodeValidator(_services.GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose() => _services.Dispose();

    private Guid Seed(HelperType type)
    {
        var id = Guid.NewGuid();
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.Helpers.Add(new Helper(id, type, $"h{id:N}", "Helper", "null", "{}", null, Guid.NewGuid(), Now));
        db.SaveChanges();
        return id;
    }

    private Task<IReadOnlyList<WorkflowValidationFinding>> Validate(Guid helperId, string? typeArgument) =>
        _validator.ValidateAsync(new WorkflowNodeValidationRequest(Guid.NewGuid(), Guid.NewGuid(), WorkflowValidationPhase.Save,
        [
            new WorkflowNodeToValidate(
                CanvasPath.Root, "set", "SetHelperValue",
                new Dictionary<string, JsonElement> { ["HelperId"] = JsonSerializer.SerializeToElement(helperId.ToString("D")) },
                new Dictionary<string, WorkflowNodeLiteral>(),
                typeArgument is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["T"] = typeArgument }),
        ]), CancellationToken.None).AsTask();

    [Theory]
    [InlineData(HelperType.Boolean, "Boolean")]
    [InlineData(HelperType.Number, "Number")]
    [InlineData(HelperType.Counter, "Int")]
    [InlineData(HelperType.DateTime, "Int")]
    public async Task The_helpers_own_term_passes(HelperType type, string term)
    {
        (await Validate(Seed(type), term)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(HelperType.Boolean, "String")]
    [InlineData(HelperType.Number, "Int")]
    [InlineData(HelperType.Counter, "Number")]
    [InlineData(HelperType.Boolean, null)]
    public async Task Another_term_is_a_mismatch_on_the_value_port(HelperType type, string? term)
    {
        var finding = (await Validate(Seed(type), term)).Should().ContainSingle().Subject;

        finding.Code.Should().Be("helper-type-argument-mismatch");
        finding.NodeId.Should().Be("set");
        finding.Port.Should().Be("Value");
    }

    [Fact]
    public async Task An_expression_derived_helper_takes_no_write()
    {
        (await Validate(Seed(HelperType.ExpressionDerived), "Boolean")).Should().ContainSingle()
            .Which.Code.Should().Be("helper-type-argument-mismatch");
    }

    [Fact]
    public async Task A_helper_id_naming_no_helper_is_no_finding()
    {
        (await Validate(Guid.NewGuid(), "Boolean")).Should().BeEmpty();
    }

    private static JsonElement Json(string json) => JsonElement.Parse(json);

    private static string TargetJson(Guid deviceId, string key) => $"{{\"deviceId\":\"{deviceId:D}\",\"key\":\"{key}\"}}";

    private static WorkflowNodeToValidate Node(string id, string block, params (string Port, string Json, string Term)[] literals) =>
        new(CanvasPath.Root, id, block, new Dictionary<string, JsonElement>(),
            literals.ToDictionary(l => l.Port, l => new WorkflowNodeLiteral(Json(l.Json), l.Term)), new Dictionary<string, string>());

    private Task<IReadOnlyList<WorkflowValidationFinding>> Validate(WorkflowValidationPhase phase, params WorkflowNodeToValidate[] nodes) =>
        _validator.ValidateAsync(new WorkflowNodeValidationRequest(Guid.NewGuid(), Guid.NewGuid(), phase, nodes), CancellationToken.None).AsTask();

    [Fact]
    public async Task A_property_literal_of_a_device_of_its_keys_type_and_term_passes()
    {
        var lamp = _devices.Add(DeviceType.Light);

        (await Validate(WorkflowValidationPhase.Publish,
            Node("set", "SetProperty", ("Target", TargetJson(lamp, "light.brightness"), "Property<Number>")))).Should().BeEmpty();
    }

    [Fact]
    public async Task An_adjusted_property_must_hold_a_number()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var target = new AdjustPropertyBlockFactory().Inputs.Single(port => port.Name == "Target").Type.ToString();

        var findings = await Validate(WorkflowValidationPhase.Publish,
            Node("up", "AdjustProperty", ("Target", TargetJson(lamp, "light.brightness"), target)),
            Node("wrong", "AdjustProperty", ("Target", TargetJson(lamp, "light.isOn"), target)));

        findings.Select(f => (f.NodeId, f.Port, f.Code)).Should().Equal(("wrong", "Target", "property.type-mismatch"));
    }

    [Fact]
    public async Task Each_finding_names_the_node_and_the_input_its_literal_feeds()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);
        var unknown = _devices.Add(DeviceType.Unknown);

        var findings = await Validate(WorkflowValidationPhase.Save,
            Node("set", "SetProperty", ("Target", TargetJson(lamp, "light.isOn"), "Property<Number>")),
            Node("get", "GetProperty", ("Target", TargetJson(wall, "light.isOn"), "Property<Boolean>")),
            Node("call", "SubWorkflow",
                ("Lamp", TargetJson(unknown, "light.isOn"), "Property<Boolean>"),
                ("Shape", "\"not-an-object\"", "Property<Boolean>")));

        findings.Select(f => (f.NodeId, f.Port, f.Code)).Should().BeEquivalentTo(new[]
        {
            ("set", "Target", "property.type-mismatch"),
            ("get", "Target", "property.key-not-in-catalogue"),
            ("call", "Lamp", "device.type-unknown"),
            ("call", "Shape", "property.target-malformed"),
        });
    }

    [Fact]
    public async Task An_unknown_device_passes_at_admission_and_a_missing_one_in_every_phase()
    {
        var unknown = _devices.Add(DeviceType.Unknown);

        (await Validate(WorkflowValidationPhase.Admission,
            Node("set", "SetProperty", ("Target", TargetJson(unknown, "light.isOn"), "Property<Boolean>")))).Should().BeEmpty();
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
            (await Validate(phase,
                Node("set", "SetProperty", ("Target", TargetJson(Guid.NewGuid(), "light.isOn"), "Property<Boolean>")))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_null_literal_of_a_nullable_property_term_is_not_checked_and_of_a_plain_one_is_malformed()
    {
        (await Validate(WorkflowValidationPhase.Save, Node("call", "SubWorkflow", ("Lamp", "null", "Property<Boolean>?")))).Should().BeEmpty();
        (await Validate(WorkflowValidationPhase.Save, Node("call", "SubWorkflow", ("Lamp", "null", "Property<Boolean>"))))
            .Should().ContainSingle().Which.Code.Should().Be("property.target-malformed");
    }

    [Fact]
    public async Task Literals_of_other_terms_are_not_property_sites_and_the_devices_are_read_once()
    {
        var lamp = _devices.Add(DeviceType.Light);

        (await Validate(WorkflowValidationPhase.Save,
            Node("set", "SetProperty", ("Target", TargetJson(lamp, "light.isOn"), "Property<Boolean>"), ("Value", "true", "Boolean")),
            Node("other", "SetProperty", ("Target", TargetJson(lamp, "light.brightness"), "Property<Number>")),
            Node("text", "Log", ("Message", "{\"deviceId\":1}", "String")))).Should().BeEmpty();
        _devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_version_without_property_literals_reads_no_device()
    {
        (await Validate(WorkflowValidationPhase.Save, Node("text", "Log", ("Message", "\"hi\"", "String")))).Should().BeEmpty();
        _devices.Reads.Should().BeEmpty();
    }

    private static string Id(Guid id) => $"\"{id:D}\"";

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public async Task A_literal_device_of_the_subtypes_type_passes_in_every_phase(WorkflowValidationPhase phase)
    {
        var lamp = _devices.Add(DeviceType.Light);

        (await Validate(phase, Node("call", "SubWorkflow", ("Lamp", Id(lamp), "LightDevice")))).Should().BeEmpty();
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public async Task A_literal_device_of_another_concrete_type_is_a_type_mismatch_on_its_node_and_input_in_every_phase(WorkflowValidationPhase phase)
    {
        var wall = _devices.Add(DeviceType.Switch);

        var finding = (await Validate(phase, Node("call", "SubWorkflow", ("Lamp", Id(wall), "LightDevice")))).Should().ContainSingle().Subject;

        finding.Code.Should().Be("device.type-mismatch");
        finding.NodeId.Should().Be("call");
        finding.Port.Should().Be("Lamp");
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save, true)]
    [InlineData(WorkflowValidationPhase.Publish, true)]
    [InlineData(WorkflowValidationPhase.Admission, false)]
    public async Task A_literal_device_with_no_type_yet_is_refused_at_save_and_publish_and_passes_at_admission(WorkflowValidationPhase phase, bool refused)
    {
        var fresh = _devices.Add(DeviceType.Unknown);

        var findings = await Validate(phase, Node("call", "SubWorkflow", ("Lamp", Id(fresh), "LightDevice")));

        if (refused)
            findings.Should().ContainSingle().Which.Code.Should().Be("device.type-unknown");
        else
            findings.Should().BeEmpty();
    }

    [Fact]
    public async Task A_literal_device_that_does_not_exist_or_is_retired_passes_in_every_phase()
    {
        foreach (var phase in Enum.GetValues<WorkflowValidationPhase>())
            (await Validate(phase, Node("call", "SubWorkflow", ("Lamp", Id(Guid.NewGuid()), "LightDevice")))).Should().BeEmpty();
    }

    [Fact]
    public async Task A_null_literal_of_a_nullable_subtype_and_a_literal_of_a_plain_device_term_read_no_device()
    {
        var wall = _devices.Add(DeviceType.Switch);

        (await Validate(WorkflowValidationPhase.Save,
            Node("call", "SubWorkflow", ("Lamp", "null", "LightDevice?"), ("Any", Id(wall), "Device"), ("Maybe", Id(wall), "Device?"))))
            .Should().BeEmpty();
        _devices.Reads.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_member_of_a_collection_literal_is_judged_and_a_finding_names_the_input()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(WorkflowValidationPhase.Save,
            Node("call", "SubWorkflow", ("Lamps", $"[{Id(lamp)},{Id(wall)}]", "Collection<LightDevice>")));

        findings.Should().ContainSingle().Which.Should().Match<WorkflowValidationFinding>(
            f => f.Code == "device.type-mismatch" && f.NodeId == "call" && f.Port == "Lamps");
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Publish)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public async Task A_nested_collection_literal_with_a_member_of_another_type_is_a_mismatch_on_its_input(WorkflowValidationPhase phase)
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(phase,
            Node("call", "SubWorkflow", ("Groups", $"[[{Id(lamp)}],[{Id(wall)}]]", "Collection<Collection<LightDevice>>")));

        findings.Should().ContainSingle().Which.Should().Match<WorkflowValidationFinding>(
            f => f.Code == "device.type-mismatch" && f.NodeId == "call" && f.Port == "Groups");
    }

    [Fact]
    public async Task A_publish_finds_a_literal_device_of_another_type_or_with_no_type_yet_and_passes_one_of_the_right_type()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);
        var fresh = _devices.Add(DeviceType.Unknown);

        var findings = await Validate(WorkflowValidationPhase.Publish,
            Node("right", "SubWorkflow", ("Lamp", Id(lamp), "LightDevice")),
            Node("wrong", "SubWorkflow", ("Lamp", Id(wall), "LightDevice")),
            Node("fresh", "SubWorkflow", ("Lamp", Id(fresh), "LightDevice")));

        findings.Select(f => (f.NodeId, f.Port, f.Code)).Should().Equal(
            ("wrong", "Lamp", "device.type-mismatch"), ("fresh", "Lamp", "device.type-unknown"));
    }

    [Fact]
    public async Task Property_and_subtype_literals_of_one_version_are_judged_with_one_read_of_the_devices()
    {
        var lamp = _devices.Add(DeviceType.Light);
        var wall = _devices.Add(DeviceType.Switch);

        var findings = await Validate(WorkflowValidationPhase.Save,
            Node("set", "SetProperty", ("Target", TargetJson(lamp, "light.isOn"), "Property<Boolean>")),
            Node("call", "SubWorkflow", ("Lamp", Id(wall), "LightDevice")));

        findings.Select(f => (f.NodeId, f.Code)).Should().Equal(("call", "device.type-mismatch"));
        _devices.Reads.Should().ContainSingle();
    }

    [Fact]
    public async Task A_subtype_literal_that_is_not_an_id_is_a_fault_the_library_never_hands_a_validator()
    {
        var act = () => Validate(WorkflowValidationPhase.Save, Node("call", "SubWorkflow", ("Lamp", "7", "LightDevice")));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_channel_literal_passes_for_a_member_of_its_list_and_each_refusal_names_its_node_and_input()
    {
        var plug = _devices.Add(DeviceType.Outlet);

        (await Validate(WorkflowValidationPhase.Publish,
            Node("call", "SubWorkflow", ("Plug", TargetJson(plug, "outlet.channels[2].isOn"), "OutletChannel")))).Should().BeEmpty();

        var wall = _devices.Add(DeviceType.Switch);
        var lamp = _devices.Add(DeviceType.Light);

        var findings = await Validate(WorkflowValidationPhase.Save,
            Node("wrongList", "SubWorkflow", ("Plug", TargetJson(wall, "switch.channels[1].isOn"), "OutletChannel")),
            Node("wrongTerm", "SubWorkflow", ("Plug", TargetJson(lamp, "light.brightness"), "SwitchChannel")),
            Node("malformed", "SubWorkflow", ("Plug", "\"outlet.channels[1].isOn\"", "OutletChannel")));

        findings.Select(f => (f.NodeId, f.Port, f.Code)).Should().BeEquivalentTo(new[]
        {
            ("wrongList", "Plug", "property.key-not-in-catalogue"),
            ("wrongTerm", "Plug", "property.type-mismatch"),
            ("malformed", "Plug", "property.target-malformed"),
        });
    }

    [Fact]
    public async Task A_null_literal_of_a_nullable_channel_term_is_not_checked_and_of_a_plain_one_is_malformed()
    {
        (await Validate(WorkflowValidationPhase.Save, Node("call", "SubWorkflow", ("Plug", "null", "OutletChannel?")))).Should().BeEmpty();
        (await Validate(WorkflowValidationPhase.Save, Node("call", "SubWorkflow", ("Plug", "null", "OutletChannel"))))
            .Should().ContainSingle().Which.Code.Should().Be("property.target-malformed");
    }

    private Task<IReadOnlyList<WorkflowValidationFinding>> ValidateNodes(WorkflowValidationPhase phase, params string[] blockTypeIds) =>
        _validator.ValidateAsync(new WorkflowNodeValidationRequest(Guid.NewGuid(), Guid.NewGuid(), phase,
            [.. blockTypeIds.Select((blockTypeId, index) => new WorkflowNodeToValidate(
                CanvasPath.Root, $"n{index}", blockTypeId,
                new Dictionary<string, JsonElement>(), new Dictionary<string, WorkflowNodeLiteral>(), new Dictionary<string, string>()))]),
            CancellationToken.None).AsTask();

    [Theory]
    [InlineData]
    [InlineData("WorkflowInput")]
    [InlineData("WorkflowInput", "WorkflowOutput")]
    public async Task A_publish_of_a_workflow_with_no_blocks_to_run_is_refused(params string[] blockTypeIds)
    {
        var finding = (await ValidateNodes(WorkflowValidationPhase.Publish, blockTypeIds)).Should().ContainSingle().Subject;

        finding.Code.Should().Be("workflow-has-no-blocks");
    }

    [Theory]
    [InlineData(WorkflowValidationPhase.Save)]
    [InlineData(WorkflowValidationPhase.Admission)]
    public async Task A_workflow_with_no_blocks_is_refused_only_when_it_is_published(WorkflowValidationPhase phase)
    {
        (await ValidateNodes(phase, "WorkflowInput", "WorkflowOutput")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_publish_of_a_workflow_with_a_block_to_run_is_not_refused_for_having_none()
    {
        (await ValidateNodes(WorkflowValidationPhase.Publish, "WorkflowInput", "Delay", "WorkflowOutput")).Should().BeEmpty();
    }
}
