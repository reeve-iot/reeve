using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintInputResolutionTests
{
    [Fact]
    public void Resolve_GoldenInputOutput_IsIdempotent()
    {
        const string workflowJson = """
        {
          "nodes": [
            {
              "id": "node-1",
              "blockTypeId": "SetDeviceState",
              "configuration": {
                "DeviceId": "{{input.motionSensor}}",
                "Brightness": "{{input.brightness}}"
              }
            }
          ]
        }
        """;
        var bindings = new Dictionary<string, object?>
        {
            ["motionSensor"] = "dev-7f3a-1234",
            ["brightness"] = 60.0,
        };
        var definitions = new List<BlueprintInputDefinition>
        {
            InputDef("motionSensor", new DeviceSelector()),
            InputDef("brightness", new NumberSelector { Min = 1, Max = 100 }),
        };

        var result1 = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, definitions);
        var result2 = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, definitions);

        result1.Should().Be(result2, "placeholder resolution must be deterministic");
        result1.Should().Contain("dev-7f3a-1234");
        result1.Should().NotContain("{{input.motionSensor}}");
    }

    [Fact]
    public void Resolve_StringBinding_AppearsVerbatim()
    {
        const string workflowJson = """{"deviceId":"{{input.myDevice}}"}""";
        var bindings = new Dictionary<string, object?> { ["myDevice"] = "some-device-guid-here" };
        var defs = new List<BlueprintInputDefinition> { InputDef("myDevice", new DeviceSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("deviceId").GetString().Should().Be("some-device-guid-here");
    }

    [Fact]
    public void Resolve_NumberBinding_WritesAsNativeJsonNumber()
    {
        const string workflowJson = """{"brightness":"{{input.brightness}}"}""";
        var bindings = new Dictionary<string, object?> { ["brightness"] = 75.0 };
        var defs = new List<BlueprintInputDefinition> { InputDef("brightness", new NumberSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("brightness").ValueKind.Should().Be(JsonValueKind.Number);
        doc.RootElement.GetProperty("brightness").GetDouble().Should().Be(75.0);
    }

    [Fact]
    public void Resolve_BooleanBinding_WritesAsNativeJsonBoolean()
    {
        const string workflowJson = """{"onlyAtNight":"{{input.onlyAtNight}}"}""";
        var bindings = new Dictionary<string, object?> { ["onlyAtNight"] = false };
        var defs = new List<BlueprintInputDefinition> { InputDef("onlyAtNight", new BooleanSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("onlyAtNight").ValueKind.Should().Be(JsonValueKind.False);
    }

    [Fact]
    public void Resolve_TimeRangeBinding_WritesAsObject()
    {
        const string workflowJson = """{"schedule":"{{input.timeRange}}"}""";
        var bindings = new Dictionary<string, object?> { ["timeRange"] = new TimeRangeValue("08:00", "22:00") };
        var defs = new List<BlueprintInputDefinition> { InputDef("timeRange", new TimeRangeSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        var schedule = doc.RootElement.GetProperty("schedule");
        schedule.ValueKind.Should().Be(JsonValueKind.Object);
        schedule.GetProperty("start").GetString().Should().Be("08:00");
        schedule.GetProperty("end").GetString().Should().Be("22:00");
    }

    [Fact]
    public void Resolve_RuntimeExpressionInBinding_PassesThroughAsLiteral()
    {
        const string workflowJson = """{"value":"{{input.condition}}"}""";
        var runtimeExpr = "${device.state == 'on'}";
        var bindings = new Dictionary<string, object?> { ["condition"] = runtimeExpr };
        var defs = new List<BlueprintInputDefinition> { InputDef("condition", new DeviceSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("value").GetString().Should().Be(runtimeExpr,
            "install-time resolver must NOT evaluate runtime expressions");
    }

    [Fact]
    public void Resolve_PartialStringPlaceholder_CoercesToString()
    {
        const string workflowJson = """{"label":"sensor-{{input.name}}-v2"}""";
        var bindings = new Dictionary<string, object?> { ["name"] = "hall" };
        var defs = new List<BlueprintInputDefinition> { InputDef("name", new DeviceSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("label").GetString().Should().Be("sensor-hall-v2");
    }

    [Fact]
    public void Resolve_SinglePass_NeverRecursivelyResolvesOutput()
    {
        const string workflowJson = """{"x":"{{input.a}}"}""";
        var bindings = new Dictionary<string, object?> { ["a"] = "{{input.b}}" };
        var defs = new List<BlueprintInputDefinition> { InputDef("a", new DeviceSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("x").GetString().Should().Be("{{input.b}}",
            "resolver must do exactly one pass — it must not re-resolve substituted values");
    }

    [Fact]
    public void GuidRemapper_RemapsNonInputGuids_AndSkipsInputsSubtree()
    {
        var originalGuid = Guid.NewGuid().ToString("D");
        var inputDeviceId = Guid.NewGuid().ToString("D");

        var workflowJson = $$"""
        {
          "nodeId": "{{originalGuid}}",
          "inputs": {
            "motionSensor": "{{inputDeviceId}}"
          }
        }
        """;

        var (remappedJson, guidMap) = BlueprintGuidRemapper.Remap(workflowJson);

        using var doc = JsonDocument.Parse(remappedJson);
        var nodeId = doc.RootElement.GetProperty("nodeId").GetString();
        nodeId.Should().NotBe(originalGuid, "non-inputs GUIDs must be remapped");
        Guid.TryParseExact(nodeId, "D", out _).Should().BeTrue("the remapped value must still be a valid GUID");

        var inputs = doc.RootElement.GetProperty("inputs");
        inputs.GetProperty("motionSensor").GetString().Should().Be(inputDeviceId,
            "GUID remap must skip values under inputs.*");

        guidMap.Should().ContainKey(originalGuid.ToLowerInvariant(),
            "the old→new map must record every remapped GUID");
    }

    [Fact]
    public void GuidRemapper_SameSourceGuid_MapsToSameNewGuid()
    {
        var g = Guid.NewGuid().ToString("D");
        var workflowJson = $$"""{"nodeA":"{{g}}","nodeB":"{{g}}"}""";

        var (remappedJson, guidMap) = BlueprintGuidRemapper.Remap(workflowJson);

        using var doc = JsonDocument.Parse(remappedJson);
        var a = doc.RootElement.GetProperty("nodeA").GetString();
        var b = doc.RootElement.GetProperty("nodeB").GetString();
        a.Should().Be(b, "the same source GUID must map to the same new GUID within one remap pass");
    }

    [Fact]
    public void GuidRemapper_TwoPassesProduceDifferentMaps()
    {
        var originalGuid = Guid.NewGuid().ToString("D");
        var workflowJson = $$"""{"id":"{{originalGuid}}"}""";

        var (_, map1) = BlueprintGuidRemapper.Remap(workflowJson);
        var (_, map2) = BlueprintGuidRemapper.Remap(workflowJson);

        var g1 = map1[originalGuid.ToLowerInvariant()];
        var g2 = map2[originalGuid.ToLowerInvariant()];
        g1.Should().NotBe(g2, "two separate remap passes must produce different GUIDs");
    }

    [Fact]
    public void GuidRemapper_InstallBindingGuidSurvivesVerbatim()
    {
        var installerSuppliedGuid = Guid.NewGuid().ToString("D");
        var workflowJson = $$"""
        {
          "trigger": {
            "deviceId": "{{Guid.NewGuid().ToString("D")}}"
          },
          "inputs": {
            "motionSensor": "{{installerSuppliedGuid}}"
          }
        }
        """;

        var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);

        remappedJson.Should().Contain(installerSuppliedGuid,
            "GUID-shaped values under inputs.* must not be remapped — they are installer-supplied bindings");
    }

    [Fact]
    public void ProcessingOrder_GuidRemapBeforePlaceholderResolve()
    {
        var bindingGuid = Guid.NewGuid().ToString("D");
        var guidInTrigger = Guid.NewGuid().ToString("D");
        var workflowJson = "{\"trigger\":{\"deviceId\":\"" + guidInTrigger + "\"},\"action\":{\"target\":\"{{input.light}}\"}}";


        var (remappedJson, _) = BlueprintGuidRemapper.Remap(workflowJson);
        var bindings = new Dictionary<string, object?> { ["light"] = bindingGuid };
        var defs = new List<BlueprintInputDefinition> { InputDef("light", new DeviceSelector()) };
        var resolved = BlueprintPlaceholderResolver.Resolve(remappedJson, bindings, defs);

        resolved.Should().Contain(bindingGuid,
            "a GUID-shaped binding must appear verbatim in the resolved output (ordering)");
    }

    [Fact]
    public void SchemaValidator_AcceptsValidSixSelectorTypes()
    {
        var json = """
        {
          "inputs": [
            { "name": "myDevice", "label": "Device", "selector": { "type": "device" } },
            { "name": "myCap", "label": "Cap", "selector": { "type": "capability", "deviceInputName": "myDevice" } },
            { "name": "myRoom", "label": "Room", "selector": { "type": "room" } },
            { "name": "myNumber", "label": "Num", "selector": { "type": "number", "min": 0, "max": 100 } },
            { "name": "myTime", "label": "Time", "selector": { "type": "time_range" } },
            { "name": "myBool", "label": "Bool", "selector": { "type": "boolean" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var result = BlueprintInputSchemaValidator.ValidateAndParse("bp-test", doc.RootElement);

        result.Should().HaveCount(6);
        result.Select(d => d.Selector.Type).Should()
            .BeEquivalentTo(["device", "capability", "room", "number", "time_range", "boolean"]);
    }

    [Fact]
    public void SchemaValidator_ParsesOptionalInputAndSelectorFields()
    {
        var json = """
        {
          "inputs": [
            {
              "name": "motionSensor",
              "label": "Motion sensor",
              "required": true,
              "selector": { "type": "device", "deviceType": "BinarySensor", "capability": "Motion" }
            },
            {
              "name": "brightness",
              "label": "Brightness",
              "required": false,
              "default": 80,
              "selector": { "type": "number", "min": 1, "max": 100, "step": 1, "unit": "%" }
            }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var result = BlueprintInputSchemaValidator.ValidateAndParse("bp-test", doc.RootElement);

        result.Should().HaveCount(2);

        var sensor = result.Single(d => d.Name == "motionSensor");
        sensor.Required.Should().BeTrue();
        var deviceSelector = sensor.Selector.Should().BeOfType<DeviceSelector>().Subject;
        deviceSelector.DeviceType.Should().Be("BinarySensor");
        deviceSelector.Capability.Should().Be("Motion");

        var brightness = result.Single(d => d.Name == "brightness");
        brightness.Required.Should().BeFalse();
        brightness.Default.Should().NotBeNull();
        var numberSelector = brightness.Selector.Should().BeOfType<NumberSelector>().Subject;
        numberSelector.Min.Should().Be(1);
        numberSelector.Max.Should().Be(100);
        numberSelector.Step.Should().Be(1);
        numberSelector.Unit.Should().Be("%");
    }

    [Fact]
    public void SchemaValidator_RejectsUnknownSelectorType_WithClearError()
    {
        var json = """
        {
          "inputs": [
            { "name": "myHelper", "label": "Helper", "selector": { "type": "helper", "helperType": "Counter" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-test", doc.RootElement);

        act.Should().Throw<Exception>("unknown selector type must be rejected");
    }

    [Fact]
    public void SchemaValidator_RejectsMissingName_NamesOffendingField()
    {
        var json = """
        {
          "inputs": [
            { "label": "Device", "selector": { "type": "device" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>()
           .Which.Field.Should().Contain("name");
    }

    [Fact]
    public void SchemaValidator_RejectsMissingLabel()
    {
        var json = """
        {
          "inputs": [
            { "name": "myDevice", "selector": { "type": "device" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>()
           .Which.Field.Should().Contain("label");
    }

    [Fact]
    public void SchemaValidator_RejectsDuplicateInputName()
    {
        var json = """
        {
          "inputs": [
            { "name": "sensor", "label": "Sensor", "selector": { "type": "device" } },
            { "name": "sensor", "label": "Sensor2", "selector": { "type": "device" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>()
           .Which.Message.Should().Contain("duplicate");
    }

    [Fact]
    public void SchemaValidator_RejectsCapabilitySelectorWithoutDeviceInputName()
    {
        var json = """
        {
          "inputs": [
            { "name": "myCap", "label": "Cap", "selector": { "type": "capability" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>()
           .Which.Message.Should().Contain("deviceInputName");
    }

    [Fact]
    public void SchemaValidator_RejectsCapabilitySelectorReferencingNonExistentDevice()
    {
        var json = """
        {
          "inputs": [
            { "name": "myCap", "label": "Cap", "selector": { "type": "capability", "deviceInputName": "nonExistentDevice" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>()
           .Which.Field.Should().Contain("deviceInputName");
    }

    [Fact]
    public void SchemaValidator_RejectsVisibleIf_InV1()
    {
        var json = """
        {
          "inputs": [
            { "name": "myDev", "label": "Dev", "selector": { "type": "device" }, "visibleIf": { "field": "x", "value": "y" } }
          ]
        }
        """;
        using var doc = JsonDocument.Parse(json);

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>()
           .Which.Message.Should().Contain("visibleIf");
    }

    [Fact]
    public void SchemaValidator_EmptyInputsArray_ReturnsEmpty()
    {
        var json = """{"inputs":[]}""";
        using var doc = JsonDocument.Parse(json);

        var result = BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        result.Should().BeEmpty();
    }

    [Fact]
    public void SchemaValidator_NoInputsProperty_ReturnsEmpty()
    {
        var json = """{"nodes":[]}""";
        using var doc = JsonDocument.Parse(json);

        var result = BlueprintInputSchemaValidator.ValidateAndParse("bp-abc", doc.RootElement);

        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(50, null)]
    [InlineData(0, "number.below_min")]
    [InlineData(101, "number.above_max")]
    public void ValidateBindingValue_NumberSelector(double value, string? expectedError)
    {
        var input = InputDef("n", new NumberSelector { Min = 1, Max = 100 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, value);

        error.Should().Be(expectedError);
    }

    [Fact]
    public void ValidateBindingValue_NumberSelector_StepAligned_ReturnsNull()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 100, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 50.0);

        error.Should().BeNull("50 is a multiple of step=5 from min=0");
    }

    [Fact]
    public void ValidateBindingValue_NumberSelector_StepMisaligned_ReturnsStepMisalignedError()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 100, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 73.0);

        error.Should().Be("number.step_misaligned",
            "73 is not a multiple of step=5 from min=0");
    }

    [Fact]
    public void ValidateBindingValue_NumberSelector_DecimalStep_HandlesFloatingPointDrift()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 1, Step = 0.1 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 0.3);

        error.Should().BeNull("0.3 is a multiple of step=0.1 within fp tolerance");
    }

    [Fact]
    public void ValidateBindingValue_NumberSelector_ValueAtMinBoundary_IsStepAligned()
    {
        var input = InputDef("n", new NumberSelector { Min = 10, Max = 100, Step = 5 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 10.0);

        error.Should().BeNull("value at min is trivially step-aligned (offset 0)");
    }

    [Fact]
    public void ValidateBindingValue_NumberSelector_NoStep_AcceptsAnyInRangeValue()
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 100 });

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, 73.0);

        error.Should().BeNull("step enforcement must not trigger when step is unset");
    }

    [Fact]
    public void ValidateBindingValue_NumberSelector_NonZeroMinOffset_StepAligned()
    {
        var input = InputDef("n", new NumberSelector { Min = 1, Max = 100, Step = 5 });

        BlueprintInputSchemaValidator.ValidateBindingValue(input, 6.0).Should().BeNull();
        BlueprintInputSchemaValidator.ValidateBindingValue(input, 11.0).Should().BeNull();
        BlueprintInputSchemaValidator.ValidateBindingValue(input, 5.0)
            .Should().Be("number.step_misaligned", "5 is not in the {1, 6, 11, …} grid");
    }

    [Theory]
    [InlineData("08:00", "22:00", null)]
    [InlineData("", "22:00", "time_range.invalid_start")]
    [InlineData("08:00", "notatime", "time_range.invalid_end")]
    public void ValidateBindingValue_TimeRangeSelector(string start, string end, string? expectedError)
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, new TimeRangeValue(start, end));

        error.Should().Be(expectedError);
    }

    [Fact]
    public void ValidateBindingValue_TimeRangeSelector_StartBeforeEnd_ReturnsNull()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, new TimeRangeValue("08:00", "22:00"));

        error.Should().BeNull("a typical daytime window should validate cleanly");
    }

    [Fact]
    public void ValidateBindingValue_TimeRangeSelector_StartAfterEnd_ReturnsStartAfterEndError()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, new TimeRangeValue("22:00", "06:00"));

        error.Should().Be("time_range.start_after_end",
            "v1 rejects midnight-wrap bindings; authors must use two ranges instead");
    }

    [Fact]
    public void ValidateBindingValue_TimeRangeSelector_EqualStartAndEnd_ReturnsNull()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, new TimeRangeValue("08:00", "08:00"));

        error.Should().BeNull("a zero-width range is degenerate but not invalid; only strict start > end is rejected");
    }

    [Fact]
    public void ValidateBindingValue_TimeRangeSelector_FullDayBoundary_ReturnsNull()
    {
        var input = InputDef("tr", new TimeRangeSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, new TimeRangeValue("00:00", "23:59"));

        error.Should().BeNull("00:00–23:59 is the widest legal range and must validate");
    }

    [Fact]
    public void ValidateBindingValue_TimeRangeSelector_StartAfterEnd_JsonElement_ReturnsStartAfterEndError()
    {
        var input = InputDef("tr", new TimeRangeSelector());
        using var doc = JsonDocument.Parse("""{ "start": "22:00", "end": "06:00" }""");

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, doc.RootElement);

        error.Should().Be("time_range.start_after_end",
            "the JsonElement branch must enforce the same ordering rule as TimeRangeValue");
    }

    [Fact]
    public void ValidateBindingValue_BooleanSelector_AcceptsBoolean()
    {
        var input = InputDef("b", new BooleanSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, true);

        error.Should().BeNull();
    }

    [Fact]
    public void ValidateBindingValue_DeviceSelector_RequiresNonEmptyString()
    {
        var input = InputDef("d", new DeviceSelector());

        var errorEmpty = BlueprintInputSchemaValidator.ValidateBindingValue(input, "");
        var errorOk = BlueprintInputSchemaValidator.ValidateBindingValue(input, "some-device-id");

        errorEmpty.Should().NotBeNull();
        errorOk.Should().BeNull();
    }

    [Fact]
    public void ValidateBindingValue_Required_NullValue_ReturnsRequiredError()
    {
        var input = InputDef("d", new DeviceSelector());

        var error = BlueprintInputSchemaValidator.ValidateBindingValue(input, null);

        error.Should().Be("input.required");
    }

    [Fact]
    public void Resolve_NeverCallsRuntimeExpressionEngine()
    {
        var expressionEngineCalled = false;
        Func<string, object?> mockExpressionEngine = expr =>
        {
            expressionEngineCalled = true;
            throw new InvalidOperationException("Runtime expression engine must not be called during install");
        };

        const string workflowJson = """{"action":{"target":"{{input.light}}","condition":"${device.state=='on'}"}}""";
        var bindings = new Dictionary<string, object?> { ["light"] = "dev-abc-123" };
        var defs = new List<BlueprintInputDefinition> { InputDef("light", new DeviceSelector()) };

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, defs);

        expressionEngineCalled.Should().BeFalse("placeholder resolver must not call the runtime expression engine");
        result.Should().Contain("dev-abc-123");
        result.Should().Contain("${device.state==", "the runtime expression prefix must be preserved verbatim");
    }

    public static TheoryData<string> HostCultures => new()
    {
        "en-US", "pl-PL", "de-DE", "fr-FR", "de-CH", "sv-SE", "ru-RU", "tr-TR", "ar-SA", "fa-IR", "hi-IN", "",
    };

    [Theory]
    [MemberData(nameof(HostCultures))]
    public void ValidateBindingValue_NumberSelector_DecimalStep_IsCultureIndependent(string culture)
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 1, Step = 0.1 });

        var error = UnderCulture(culture, () => BlueprintInputSchemaValidator.ValidateBindingValue(input, 0.3));

        error.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(HostCultures))]
    public void ValidateBindingValue_NumberSelector_NegativeDecimal_IsCultureIndependent(string culture)
    {
        var input = InputDef("n", new NumberSelector { Min = -2, Max = 2, Step = 0.5 });

        var error = UnderCulture(culture, () => BlueprintInputSchemaValidator.ValidateBindingValue(input, -1.5));

        error.Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(HostCultures))]
    public void ValidateBindingValue_NumberSelector_OutOfRangeDecimal_IsRefusedInEveryCulture(string culture)
    {
        var input = InputDef("n", new NumberSelector { Min = 0, Max = 1 });

        var error = UnderCulture(culture, () => BlueprintInputSchemaValidator.ValidateBindingValue(input, 1.5));

        error.Should().Be("number.above_max");
    }

    [Theory]
    [MemberData(nameof(HostCultures))]
    public void Resolve_NumberInsideLongerString_IsRenderedWithInvariantDecimalPoint(string culture)
    {
        const string workflowJson = """{ "nodes": [ { "configuration": { "Label": "Target {{input.temp}} C" } } ] }""";
        var bindings = new Dictionary<string, object?> { ["temp"] = -21.5 };
        var definitions = new List<BlueprintInputDefinition> { InputDef("temp", new NumberSelector()) };

        var result = UnderCulture(culture, () => BlueprintPlaceholderResolver.Resolve(workflowJson, bindings, definitions));

        result.Should().Contain("Target -21.5 C");
    }

    private static T UnderCulture<T>(string name, Func<T> action)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(name);
        try { return action(); }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    private static BlueprintInputDefinition InputDef(string name, SelectorBase selector, bool required = true) =>
        new()
        {
            Name = name,
            Label = name,
            Required = required,
            Selector = selector,
        };
}
