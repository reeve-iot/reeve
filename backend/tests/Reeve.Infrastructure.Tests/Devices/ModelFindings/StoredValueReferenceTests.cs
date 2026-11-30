using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

internal static class StoredValueScan
{
    public static IReadOnlyList<DeviceModelFindingProposal> Of(IReadOnlyList<DeviceReference> references, DeviceType type, params CapabilityAvailability[] capabilities) =>
        DeviceModelRevalidator.EvaluateReferences(
            new DeviceModelScanInput(ScanSources.From([new CapabilityAvailabilityDescriptor(type, capabilities)]),
                new Dictionary<ChannelRenumberKey, int?>(), null),
            references, RevalidationMode.Structural, ScanScope.Complete).Findings;

    public static CapabilityAvailability Mode(params string[] tokens) =>
        new("climate.mode", CapabilityKind.Enum, true, "Mode", AllowedTokens: tokens);

    public static CapabilityAvailability Brightness(double max) =>
        new("light.brightness", CapabilityKind.Number, true, "Brightness", Min: 0, Max: max);

    public static CapabilityAvailability Areas(params string[] tokens) =>
        new("vacuum.selectedAreas", CapabilityKind.TokenSet, true, "Areas", AllowedTokens: tokens);
}

public sealed class WorkflowSetDeviceStateValueTests
{
    private const string ValueChanged = "device.capability.value-domain-changed";
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly Guid WorkflowId = Guid.NewGuid();

    private static IReadOnlyList<DeviceReference> References(string key, string? kind, string valueJson, string edges = "") =>
        WorkflowReferenceDefinitionReader.Read(WorkflowId,
            "{\"nodes\":[{\"id\":\"set\",\"blockTypeId\":\"SetDeviceState\",\"configuration\":{\"DeviceId\":\"" + DeviceId
            + "\",\"CanonicalCapabilityKey\":\"" + key + "\"," + (kind is null ? "" : "\"Kind\":\"" + kind + "\",") + "\"Value\":" + valueJson
            + "}}],\"edges\":[" + edges + "]}");

    private static string LiteralEdge(string literalJson) =>
        "{\"sourceNodeId\":\"src\",\"targetNodeId\":\"set\",\"mappings\":{\"Value\":{\"type\":\"literal\",\"literalValue\":" + literalJson + "}}}";

    [Fact]
    public void A_literal_token_removed_from_the_set_raises_the_finding_on_the_workflow()
    {
        var references = References("climate.mode", "Enum", "\"cool\"");

        var finding = StoredValueScan.Of(references, DeviceType.Climate, StoredValueScan.Mode("heat", "auto")).Should().ContainSingle().Which;

        finding.Code.Should().Be(ValueChanged);
        finding.Reference.ObjectType.Should().Be("workflow");
        finding.Reference.ObjectId.Should().Be(WorkflowId);
    }

    [Fact]
    public void A_literal_token_still_in_the_set_raises_nothing()
    {
        StoredValueScan.Of(References("climate.mode", "Enum", "\"heat\""), DeviceType.Climate, StoredValueScan.Mode("heat", "auto"))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("80", true)]
    [InlineData("\"80\"", true)]
    [InlineData("20", false)]
    public void A_literal_number_is_judged_against_the_narrowed_range(string value, bool raises)
    {
        var findings = StoredValueScan.Of(References("light.brightness", "Number", value), DeviceType.Light, StoredValueScan.Brightness(50));

        findings.Select(finding => finding.Code).Should().BeEquivalentTo(raises ? [ValueChanged] : Array.Empty<string>());
    }

    [Theory]
    [InlineData("\"NaN\"")]
    [InlineData("\"Infinity\"")]
    [InlineData("\"-Infinity\"")]
    [InlineData("\"1e400\"")]
    public void A_non_finite_number_as_text_is_listed_with_no_stored_value(string value)
    {
        var references = References("light.brightness", "Number", value);

        references.Should().ContainSingle().Which.StoredValue.Should().BeNull();
        StoredValueScan.Of(references, DeviceType.Light, StoredValueScan.Brightness(50)).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_token_set_member_removed_from_the_set_raises_the_finding()
    {
        StoredValueScan.Of(References("vacuum.selectedAreas", "TokenSet", "[\"kitchen\",\"attic\"]"), DeviceType.Vacuum,
                StoredValueScan.Areas("kitchen"))
            .Should().ContainSingle().Which.Code.Should().Be(ValueChanged);
    }

    [Fact]
    public void A_token_set_written_as_the_editor_writes_it_is_judged()
    {
        var asEditorWritesIt = JsonSerializer.Serialize("[\"kitchen\",\"attic\"]");

        StoredValueScan.Of(References("vacuum.selectedAreas", "TokenSet", asEditorWritesIt), DeviceType.Vacuum, StoredValueScan.Areas("kitchen"))
            .Should().ContainSingle().Which.Code.Should().Be(ValueChanged);
        StoredValueScan.Of(References("vacuum.selectedAreas", "TokenSet", asEditorWritesIt), DeviceType.Vacuum, StoredValueScan.Areas("kitchen", "attic"))
            .Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"kitchen\"")]
    [InlineData("\"[\\\"kitchen\\\", 3]\"")]
    [InlineData("[\"kitchen\", 3]")]
    [InlineData("[\"kitchen\", null]")]
    [InlineData("{\"area\":\"attic\"}")]
    public void A_token_set_the_block_would_refuse_is_left_unjudged(string valueJson)
    {
        var references = References("vacuum.selectedAreas", "TokenSet", valueJson);

        references.Should().ContainSingle().Which.StoredValue.Should().BeNull();
        StoredValueScan.Of(references, DeviceType.Vacuum, StoredValueScan.Areas("living")).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bogus")]
    [InlineData("2")]
    [InlineData("Enum,Number")]
    [InlineData("enum")]
    public void A_missing_or_unrecognised_kind_carries_no_stored_value(string? kind)
    {
        References("climate.mode", kind, "\"cool\"").Should().ContainSingle().Which.StoredValue.Should().BeNull();
    }

    [Theory]
    [InlineData("[\"kitchen\", \"expr: ${trigger.area}\"]")]
    [InlineData("\"[\\\"kitchen\\\", \\\"expr: ${trigger.area}\\\"]\"")]
    public void A_token_set_holding_an_expression_token_carries_no_stored_value(string valueJson)
    {
        var references = References("vacuum.selectedAreas", "TokenSet", valueJson);

        references.Should().ContainSingle().Which.StoredValue.Should().BeNull();
        StoredValueScan.Of(references, DeviceType.Vacuum, StoredValueScan.Areas("living")).Should().BeEmpty();
    }

    [Fact]
    public void A_literal_edge_replaces_the_configured_value_and_is_judged()
    {
        var references = References("climate.mode", "Enum", "\"heat\"", LiteralEdge("\"cool\""));

        references.Should().ContainSingle().Which.StoredValue!.TokenValue.Should().Be("cool");
        StoredValueScan.Of(references, DeviceType.Climate, StoredValueScan.Mode("heat", "auto")).Should().ContainSingle()
            .Which.Code.Should().Be(ValueChanged);
    }

    [Fact]
    public void A_literal_number_edge_is_judged()
    {
        StoredValueScan.Of(References("light.brightness", "Number", "10", LiteralEdge("80")), DeviceType.Light, StoredValueScan.Brightness(50))
            .Should().ContainSingle().Which.Code.Should().Be(ValueChanged);
    }

    [Fact]
    public void An_expression_literal_edge_carries_no_stored_value()
    {
        References("climate.mode", "Enum", "\"cool\"", LiteralEdge("\"expr: ${trigger.mode}\"")).Should().ContainSingle()
            .Which.StoredValue.Should().BeNull();
    }

    [Fact]
    public void An_expression_value_carries_no_stored_value()
    {
        var references = References("climate.mode", "Enum", "\"expr: ${trigger.mode}\"");

        references.Should().ContainSingle().Which.StoredValue.Should().BeNull();
        StoredValueScan.Of(references, DeviceType.Climate, StoredValueScan.Mode("heat")).Should().BeEmpty();
    }

    [Fact]
    public void A_wired_value_carries_no_stored_value()
    {
        var edge = "{\"sourceNodeId\":\"src\",\"targetNodeId\":\"set\",\"mappings\":{\"Value\":{\"type\":\"direct\",\"sourceOutputName\":\"Mode\"}}}";
        var references = References("climate.mode", "Enum", "\"cool\"", edge);

        references.Should().ContainSingle().Which.StoredValue.Should().BeNull();
        StoredValueScan.Of(references, DeviceType.Climate, StoredValueScan.Mode("heat")).Should().BeEmpty();
    }

    [Fact]
    public void A_read_block_carries_no_stored_value()
    {
        var json = "{\"nodes\":[{\"id\":\"get\",\"blockTypeId\":\"GetDeviceNumberProperty\",\"configuration\":{\"Device\":\"" + DeviceId
            + "\",\"CanonicalCapabilityKey\":\"light.brightness\",\"Kind\":\"Number\",\"Value\":80}}],\"edges\":[]}";

        WorkflowReferenceDefinitionReader.Read(WorkflowId, json).Should().ContainSingle().Which.StoredValue.Should().BeNull();
    }
}

public sealed class WorkflowSetPropertyValueTests
{
    private const string ValueChanged = "device.capability.value-domain-changed";
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly Guid WorkflowId = Guid.NewGuid();

    private static IReadOnlyList<DeviceReference> References(string block, string key, string? valueMappingJson)
    {
        var target = "\"Target\":{\"type\":\"literal\",\"literalValue\":{\"deviceId\":\"" + DeviceId.ToString("D") + "\",\"key\":\"" + key + "\"}}";
        var value = valueMappingJson is null ? "" : ",\"Value\":" + valueMappingJson;
        return WorkflowReferenceDefinitionReader.Read(WorkflowId,
            "{\"nodes\":[{\"id\":\"__workflow_input__\",\"blockTypeId\":\"WorkflowInput\"},{\"id\":\"set\",\"blockTypeId\":\"" + block
            + "\"}],\"edges\":[{\"id\":\"e\",\"sourceNodeId\":\"__workflow_input__\",\"targetNodeId\":\"set\",\"mappings\":{" + target + value + "}}]}");
    }

    private static IReadOnlyList<DeviceReference> Literal(string key, string literalJson) =>
        References("SetProperty", key, "{\"type\":\"literal\",\"literalValue\":" + literalJson + "}");

    [Theory]
    [InlineData("\"cool\"", true)]
    [InlineData("\"heat\"", false)]
    public void A_literal_token_is_judged_against_the_narrowed_set(string literalJson, bool raises)
    {
        var findings = StoredValueScan.Of(Literal("climate.mode", literalJson), DeviceType.Climate, StoredValueScan.Mode("heat", "auto"));

        findings.Select(finding => finding.Code).Should().BeEquivalentTo(raises ? [ValueChanged] : Array.Empty<string>());
        if (raises)
        {
            findings[0].Reference.ObjectType.Should().Be("workflow");
            findings[0].Reference.ObjectId.Should().Be(WorkflowId);
        }
    }

    [Theory]
    [InlineData("80", true)]
    [InlineData("20", false)]
    [InlineData("20.5", false)]
    public void A_literal_number_is_judged_against_the_narrowed_range(string literalJson, bool raises)
    {
        StoredValueScan.Of(Literal("light.brightness", literalJson), DeviceType.Light, StoredValueScan.Brightness(50))
            .Select(finding => finding.Code).Should().BeEquivalentTo(raises ? [ValueChanged] : Array.Empty<string>());
    }

    [Fact]
    public void A_literal_token_set_member_removed_from_the_set_raises_the_finding()
    {
        var references = Literal("vacuum.selectedAreas", "[\"kitchen\",\"attic\"]");

        references.Should().ContainSingle().Which.StoredValue!.TokensValue.Should().Equal("kitchen", "attic");
        StoredValueScan.Of(references, DeviceType.Vacuum, StoredValueScan.Areas("kitchen")).Should().ContainSingle().Which.Code.Should().Be(ValueChanged);
    }

    [Theory]
    [InlineData("light.brightness", "\"80\"")]
    [InlineData("vacuum.selectedAreas", "\"[\\\"kitchen\\\"]\"")]
    [InlineData("vacuum.selectedAreas", "[\"kitchen\", 3]")]
    [InlineData("climate.mode", "3")]
    [InlineData("climate.mode", "\" \"")]
    [InlineData("climate.mode", "\"expr: ${trigger.mode}\"")]
    [InlineData("vacuum.selectedAreas", "[\"kitchen\", \"expr: ${trigger.area}\"]")]
    [InlineData("light.isOn", "true")]
    public void A_literal_off_the_literal_form_of_its_kind_or_without_a_domain_carries_no_stored_value(string key, string literalJson)
    {
        var references = Literal(key, literalJson);

        references.Should().ContainSingle().Which.Should().Match<DeviceReference>(reference =>
            reference.Kind == DeviceReferenceKind.Write && reference.StoredValue == null);
    }

    [Fact]
    public void A_wired_value_carries_no_stored_value()
    {
        References("SetProperty", "climate.mode", "{\"sourceOutputName\":\"mode\"}").Should().ContainSingle()
            .Which.StoredValue.Should().BeNull();
    }

    [Theory]
    [InlineData("GetProperty")]
    [InlineData("WaitForProperty")]
    public void A_read_block_carries_no_stored_value(string block)
    {
        References(block, "climate.mode", "{\"type\":\"literal\",\"literalValue\":\"cool\"}").Should().ContainSingle()
            .Which.Should().Match<DeviceReference>(reference => reference.Kind == DeviceReferenceKind.StateRead && reference.StoredValue == null);
    }
}

public sealed class AutomationTriggerValueTests
{
    private const string ValueChanged = "device.capability.value-domain-changed";
    private static readonly Guid DeviceId = Guid.NewGuid();
    private static readonly Guid AutomationId = Guid.NewGuid();

    private static IReadOnlyList<DeviceReference> References(string key, string toValue, string? @operator = null, string type = "StateChange",
        string? fromValue = null) =>
        ReferencesRaw(key, "\"" + toValue + "\"", @operator, type, fromValue);

    private static IReadOnlyList<DeviceReference> ReferencesRaw(string key, string toValueJson, string? @operator = null, string type = "StateChange",
        string? fromValue = null)
    {
        var operatorJson = @operator is null ? "" : ",\"operator\":\"" + @operator + "\"";
        var fromJson = fromValue is null ? "" : ",\"fromValue\":\"" + fromValue + "\"";
        var trigger = new AutomationTrigger(Guid.NewGuid(), AutomationId, type,
            "{\"deviceId\":\"" + DeviceId + "\",\"canonicalCapabilityKey\":\"" + key + "\",\"toValue\":" + toValueJson + operatorJson + fromJson + "}",
            true, DateTimeOffset.UtcNow);
        return AutomationTriggerReferenceSource.Read([trigger], DeviceId);
    }

    [Fact]
    public void A_trigger_with_an_invalid_device_id_does_not_hide_a_valid_sibling_reference()
    {
        var now = DateTimeOffset.UtcNow;
        var malformed = new AutomationTrigger(Guid.NewGuid(), AutomationId, "StateChange",
            "{\"deviceId\":\"\\uD800\"}", true, now);
        var valid = new AutomationTrigger(Guid.NewGuid(), AutomationId, "DeviceEvent",
            "{\"deviceId\":\"" + DeviceId + "\",\"buttonIndex\":2}", true, now);

        AutomationTriggerReferenceSource.Read([malformed, valid], DeviceId).Should().ContainSingle()
            .Which.DeviceId.Should().Be(DeviceId);
    }

    [Fact]
    public void A_bare_number_target_is_judged_like_its_text()
    {
        StoredValueScan.Of(ReferencesRaw("light.brightness", "80", "eq"), DeviceType.Light, StoredValueScan.Brightness(50))
            .Should().ContainSingle().Which.Code.Should().Be(ValueChanged);
        StoredValueScan.Of(ReferencesRaw("light.brightness", "40", "eq"), DeviceType.Light, StoredValueScan.Brightness(50)).Should().BeEmpty();
    }

    [Fact]
    public void A_from_value_outside_the_narrowed_set_raises_the_finding_on_the_automation()
    {
        var references = References("climate.mode", "heat", "eq", fromValue: "cool");

        var finding = StoredValueScan.Of(references, DeviceType.Climate, StoredValueScan.Mode("heat", "auto")).Should().ContainSingle().Which;

        finding.Code.Should().Be(ValueChanged);
        finding.Reference.ObjectType.Should().Be("automation");
        finding.Reference.ObjectId.Should().Be(AutomationId);
    }

    [Fact]
    public void A_transition_with_both_values_inside_the_domain_raises_nothing()
    {
        StoredValueScan.Of(References("climate.mode", "heat", "eq", fromValue: "auto"), DeviceType.Climate, StoredValueScan.Mode("heat", "auto"))
            .Should().BeEmpty();
    }

    [Fact]
    public void A_transition_whose_both_values_left_the_domain_raises_one_finding_per_value()
    {
        var references = References("climate.mode", "cool", "eq", fromValue: "dry");

        references.Select(reference => reference.Reference).Should().OnlyHaveUniqueItems();
        StoredValueScan.Of(references, DeviceType.Climate, StoredValueScan.Mode("heat", "auto"))
            .Select(finding => finding.Reference.Reference).Should().BeEquivalentTo(references.Select(reference => reference.Reference));
    }

    [Theory]
    [InlineData("heat", "dry", true)]
    [InlineData("cool", "auto", false)]
    public void The_from_value_and_the_target_value_are_judged_separately(string toValue, string fromValue, bool fromRaises)
    {
        var findings = StoredValueScan.Of(References("climate.mode", toValue, "eq", fromValue: fromValue), DeviceType.Climate,
            StoredValueScan.Mode(fromRaises ? "heat" : "auto", fromRaises ? "auto" : "dry"));

        var finding = findings.Should().ContainSingle().Which;
        finding.Reference.Reference.EndsWith(":from", StringComparison.Ordinal).Should().Be(fromRaises);
    }

    [Fact]
    public void A_trigger_value_outside_the_narrowed_set_raises_the_finding_on_the_automation()
    {
        var finding = StoredValueScan.Of(References("climate.mode", "cool"), DeviceType.Climate, StoredValueScan.Mode("heat", "auto"))
            .Should().ContainSingle().Which;

        finding.Code.Should().Be(ValueChanged);
        finding.Reference.ObjectType.Should().Be("automation");
        finding.Reference.ObjectId.Should().Be(AutomationId);
    }

    [Fact]
    public void A_trigger_value_still_inside_the_domain_raises_nothing()
    {
        StoredValueScan.Of(References("climate.mode", "heat"), DeviceType.Climate, StoredValueScan.Mode("heat", "auto")).Should().BeEmpty();
        StoredValueScan.Of(References("light.brightness", "40", "eq"), DeviceType.Light, StoredValueScan.Brightness(50)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("gt")]
    [InlineData("gte")]
    [InlineData("lt")]
    [InlineData("lte")]
    public void An_ordering_operator_threshold_is_not_judged_on_membership(string @operator)
    {
        StoredValueScan.Of(References("light.brightness", "80", @operator), DeviceType.Light, StoredValueScan.Brightness(50)).Should().BeEmpty();
    }

    [Fact]
    public void An_equality_trigger_value_above_the_narrowed_range_raises_the_finding()
    {
        StoredValueScan.Of(References("light.brightness", "80", "eq"), DeviceType.Light, StoredValueScan.Brightness(50))
            .Should().ContainSingle().Which.Code.Should().Be(ValueChanged);
    }

    [Fact]
    public void A_trigger_of_another_type_carries_no_value()
    {
        References("climate.mode", "cool", type: "DeviceEvent").Should().NotBeEmpty().And.OnlyContain(reference => reference.StoredText == null);
    }
}
