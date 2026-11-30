using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Blueprints;

namespace Reeve.Infrastructure.Tests.Blueprints;

public sealed class BlueprintDefaultBindingsTests
{
    private static BlueprintInputDefinition Input(string name, object? @default, SelectorBase selector) =>
        new() { Name = name, Label = name, Required = true, Default = @default, Selector = selector };

    private static readonly IReadOnlyList<BlueprintInputDefinition> Defs =
    [
        Input("on", true, new BooleanSelector()),
        Input("level", 7.0, new NumberSelector()),
        Input("plain", null, new DeviceSelector()),
        Input("window", new TimeRangeValue("08:00", "09:00"), new TimeRangeSelector()),
    ];

    [Fact]
    public void Missing_input_takes_its_default()
    {
        var merged = BlueprintDefaultBindings.Apply(new Dictionary<string, object?>(), Defs);

        Json(merged["on"]).Should().Be("true");
        Json(merged["level"]).Should().Be("7");
        Json(merged["window"]).Should().Be("""{"start":"08:00","end":"09:00"}""");
    }

    private static string Json(object? value) => value.Should().BeOfType<JsonElement>().Subject.GetRawText();

    [Fact]
    public void Null_binding_takes_the_default()
    {
        var merged = BlueprintDefaultBindings.Apply(
            new Dictionary<string, object?> { ["on"] = null, ["level"] = JsonDocument.Parse("null").RootElement }, Defs);

        Json(merged["on"]).Should().Be("true");
        Json(merged["level"]).Should().Be("7");
    }

    [Fact]
    public void Explicit_value_wins_over_the_default()
    {
        var merged = BlueprintDefaultBindings.Apply(new Dictionary<string, object?> { ["level"] = 3.0 }, Defs);

        merged["level"].Should().Be(3.0);
    }

    [Fact]
    public void Explicit_false_and_zero_win_over_the_default()
    {
        var merged = BlueprintDefaultBindings.Apply(
            new Dictionary<string, object?> { ["on"] = false, ["level"] = 0.0 }, Defs);

        merged["on"].Should().Be(false);
        merged["level"].Should().Be(0.0);
    }

    [Fact]
    public void Input_without_a_default_stays_missing()
    {
        var merged = BlueprintDefaultBindings.Apply(null, Defs);

        merged.Should().NotContainKey("plain");
    }

    [Fact]
    public void Resolver_writes_defaulted_values_with_their_json_type()
    {
        const string workflowJson = """{"on":"{{input.on}}","level":"{{input.level}}","window":"{{input.window}}","text":"level {{input.level}}"}""";
        var merged = BlueprintDefaultBindings.Apply(null, Defs);

        var result = BlueprintPlaceholderResolver.Resolve(workflowJson, merged, Defs);

        result.Should().NotContain("{{input.");
        using var doc = JsonDocument.Parse(result);
        doc.RootElement.GetProperty("on").ValueKind.Should().Be(JsonValueKind.True);
        doc.RootElement.GetProperty("level").GetDouble().Should().Be(7);
        doc.RootElement.GetProperty("level").ValueKind.Should().Be(JsonValueKind.Number);
        doc.RootElement.GetProperty("window").GetProperty("start").GetString().Should().Be("08:00");
        doc.RootElement.GetProperty("text").GetString().Should().Be("level 7");
    }

    [Fact]
    public void Schema_parser_reads_a_time_range_default_as_a_time_range()
    {
        using var doc = JsonDocument.Parse("""
        {"inputs":[{"name":"window","label":"Window","default":{"start":"08:00","end":"09:00"},"selector":{"type":"time_range"}}]}
        """);

        var defs = BlueprintInputSchemaValidator.ValidateAndParse("bp", doc.RootElement);

        defs.Single().Default.Should().Be(new TimeRangeValue("08:00", "09:00"));
    }

    [Fact]
    public void Resolver_renders_a_defaulted_bool_inside_a_longer_string_as_json_does()
    {
        var merged = BlueprintDefaultBindings.Apply(null, Defs);

        var result = BlueprintPlaceholderResolver.Resolve("""{"text":"armed: {{input.on}}"}""", merged, Defs);

        JsonDocument.Parse(result).RootElement.GetProperty("text").GetString().Should().Be("armed: true");
    }

    [Fact]
    public void Defaulted_time_range_validates_like_a_client_binding()
    {
        var merged = BlueprintDefaultBindings.Apply(null, Defs);
        var window = Defs.Single(d => d.Name == "window");

        BlueprintInputSchemaValidator.ValidateBindingValue(window, merged["window"]).Should().BeNull();
        JsonSerializer.Serialize(merged).Should().Contain("\"start\":\"08:00\"");
    }

    [Theory]
    [InlineData("""{"name":"on","label":"On","default":"true","selector":{"type":"boolean"}}""")]
    [InlineData("""{"name":"n","label":"N","default":"5","selector":{"type":"number"}}""")]
    [InlineData("""{"name":"n","label":"N","default":500,"selector":{"type":"number","max":100}}""")]
    [InlineData("""{"name":"w","label":"W","default":{"start":"10:00","end":"09:00"},"selector":{"type":"time_range"}}""")]
    [InlineData("""{"name":"w","label":"W","default":{"from":"10:00"},"selector":{"type":"time_range"}}""")]
    public void Schema_rejects_a_default_that_does_not_fit_its_selector(string input)
    {
        using var doc = JsonDocument.Parse($$"""{"inputs":[{{input}}]}""");

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>().Which.Message.Should().Contain("default");
    }

    [Fact]
    public void Schema_accepts_well_formed_defaults()
    {
        using var doc = JsonDocument.Parse("""
        {"inputs":[
          {"name":"on","label":"On","default":false,"selector":{"type":"boolean"}},
          {"name":"n","label":"N","default":50,"selector":{"type":"number","min":0,"max":100}}
        ]}
        """);

        BlueprintInputSchemaValidator.ValidateAndParse("bp", doc.RootElement).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("""{"name":"d","label":"D","default":5,"selector":{"type":"device"}}""", "value.empty")]
    [InlineData("""{"name":"r","label":"R","default":true,"selector":{"type":"room"}}""", "value.empty")]
    [InlineData("""{"name":"r","label":"R","default":{"a":1},"selector":{"type":"room"}}""", "value.empty")]
    [InlineData("""{"name":"w","label":"W","default":"08:00-09:00","selector":{"type":"time_range"}}""", "time_range.invalid_start")]
    [InlineData("""{"name":"w","label":"W","default":{"start":8,"end":9},"selector":{"type":"time_range"}}""", "time_range.invalid_start")]
    [InlineData("""{"name":"n","label":"N","default":[1],"selector":{"type":"number"}}""", "number.invalid")]
    public void Schema_reports_a_wrong_kind_default_as_a_schema_error_with_the_selector_error(string input, string error)
    {
        using var doc = JsonDocument.Parse($$"""{"inputs":[{{input}}]}""");

        var act = () => BlueprintInputSchemaValidator.ValidateAndParse("bp", doc.RootElement);

        act.Should().Throw<InvalidBlueprintInputSchemaException>().Which.Message.Should().Contain(error);
    }

    [Theory]
    [InlineData("device", "5", "value.empty")]
    [InlineData("room", "true", "value.empty")]
    [InlineData("time_range", "\"08:00-09:00\"", "time_range.invalid_start")]
    [InlineData("time_range", """{"start":8,"end":9}""", "time_range.invalid_start")]
    [InlineData("number", "\"5\"", "number.invalid")]
    [InlineData("boolean", "\"x\"", "boolean.invalid")]
    public void A_wrong_kind_request_binding_is_a_validation_error_not_an_exception(string selectorType, string json, string error)
    {
        SelectorBase selector = selectorType switch
        {
            "device" => new DeviceSelector(),
            "room" => new RoomSelector(),
            "time_range" => new TimeRangeSelector(),
            "number" => new NumberSelector(),
            _ => new BooleanSelector(),
        };
        var input = new BlueprintInputDefinition { Name = "x", Label = "x", Required = true, Selector = selector };

        BlueprintInputSchemaValidator.ValidateBindingValue(input, JsonDocument.Parse(json).RootElement)
            .Should().Be(error);
    }
}
