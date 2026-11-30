using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Core.Expressions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDeviceNamespaceResolverTests
{
    private static CanonicalCapabilityStateValue Toggle(bool value) => new(CapabilityKind.Toggle, Toggle: value);

    private static CanonicalCapabilityStateValue Number(double value) => new(CapabilityKind.Number, Number: value);

    private static CanonicalCapabilityStateValue Text(CapabilityKind kind, string value) => new(kind, Text: value);

    private static readonly HelperDeviceReading Lamp = new(
        ["light.isOn", "light.brightness", "light.effect", "light.color", "switch.channels", "lock.lockState", "lock.changedBy", "vacuum.selectedAreas", "light.nonsense"],
        new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.isOn"] = Toggle(true),
            ["light.brightness"] = Number(42),
            ["light.effect"] = Text(CapabilityKind.OpenEnum, "rainbow"),
            ["lock.lockState"] = Text(CapabilityKind.Enum, "locked"),
            ["lock.changedBy"] = Text(CapabilityKind.Text, "keypad"),
            ["vacuum.selectedAreas"] = new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = ["kitchen", "hall"] },
            ["light.color"] = null,
        },
        JsonSerializer.SerializeToElement(new { temp = 21.5, scene = (string?)null }));

    private static readonly HelperDeviceReading Bare = new(["light.isOn", "light.brightness"], new Dictionary<string, CanonicalCapabilityStateValue?>
    {
        ["light.isOn"] = Toggle(false),
        ["light.brightness"] = null,
    }, null);

    private static readonly IReadOnlyDictionary<string, HelperDeviceReading> Readings =
        new Dictionary<string, HelperDeviceReading>(StringComparer.Ordinal) { ["Lamp"] = Lamp, ["Bare"] = Bare };

    private static readonly ExpressionNamespaceBinding Device = HelperDeviceNamespaces.Device(Readings);

    private static readonly ExpressionNamespaceBinding Raw = HelperDeviceNamespaces.Raw(Readings);

    private static ExpressionTypingScope TypingScope() => new ExpressionTypingScope.Builder().Namespace(Device).Namespace(Raw).Build();

    private static ExpressionEvaluationScope EvaluationScope() =>
        new ExpressionEvaluationScope.Builder().Namespace(Device).Namespace(Raw).Build();

    private static object? Evaluate(string expression)
    {
        var typed = ExpressionTyper.Type(expression, TypingScope());
        typed.Tree.Should().NotBeNull(typed.Refusal?.Message);
        return TypedExpressionEvaluator.Evaluate(typed.Tree!, EvaluationScope());
    }

    [Fact]
    public void A_three_segment_catalogue_key_is_not_addressable_because_a_namespace_key_has_one_length()
    {
        var plug = new HelperDeviceReading(["outlet.power.power"], new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["outlet.power.power"] = Number(12),
        }, null);
        var device = HelperDeviceNamespaces.Device(new Dictionary<string, HelperDeviceReading> { ["Plug"] = plug });

        device.StaticCheck.CheckWithKeyType(["Plug", "outlet", "power"]).Should().Be(NamespacePathCheckAnswer.No);
        device.Resolver.Resolve(["Plug", "outlet", "power"]).Should().Be(ResolveResult.Failed());
    }

    [Fact]
    public void The_namespaces_take_a_name_and_a_two_segment_key_and_a_name_alone()
    {
        Device.Resolver.Namespace.Should().Be("device");
        Device.KeySegments.Should().Be(3);
        Raw.Resolver.Namespace.Should().Be("deviceRaw");
        Raw.KeySegments.Should().Be(1);
    }

    [Theory]
    [InlineData("light.isOn", "Boolean")]
    [InlineData("light.brightness", "Number")]
    [InlineData("light.effect", "String")]
    [InlineData("lock.lockState", "String")]
    [InlineData("lock.changedBy", "String")]
    [InlineData("vacuum.selectedAreas", "Collection<String>")]
    public void A_declared_key_is_answered_with_the_term_of_its_kind(string key, string term)
    {
        var parts = key.Split('.');

        Device.StaticCheck.CheckWithKeyType(["Lamp", parts[0], parts[1]])
            .Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, term));
    }

    [Theory]
    [InlineData("light", "color")]
    [InlineData("switch", "channels")]
    [InlineData("light", "nonsense")]
    [InlineData("light", "hue")]
    [InlineData("sensor", "temperature")]
    public void A_key_of_kind_Color_or_Channel_or_outside_the_catalogue_or_undeclared_is_refused(string type, string member)
    {
        Device.StaticCheck.CheckWithKeyType(["Lamp", type, member]).Should().Be(NamespacePathCheckAnswer.No);
        Device.Resolver.Resolve(["Lamp", type, member]).Found.Should().BeFalse();
    }

    [Theory]
    [InlineData("Hall")]
    [InlineData("lamp")]
    public void A_device_the_snapshot_does_not_hold_is_no_path(string name)
    {
        Device.StaticCheck.CheckWithKeyType([name, "light", "isOn"]).Should().Be(NamespacePathCheckAnswer.No);
        Raw.StaticCheck.CheckWithKeyType([name]).Should().Be(NamespacePathCheckAnswer.No);
    }

    [Fact]
    public void A_key_shorter_or_longer_than_the_namespace_takes_is_no_path()
    {
        Device.StaticCheck.CheckWithKeyType(["Lamp", "light"]).Should().Be(NamespacePathCheckAnswer.No);
        Device.StaticCheck.CheckWithKeyType(["Lamp", "light", "isOn", "x"]).Should().Be(NamespacePathCheckAnswer.No);
        Raw.StaticCheck.CheckWithKeyType([]).Should().Be(NamespacePathCheckAnswer.No);
        Raw.StaticCheck.CheckWithKeyType(["Lamp", "temp"]).Should().Be(NamespacePathCheckAnswer.No);
    }

    [Fact]
    public void The_resolver_reads_each_value_in_the_CLR_type_of_its_term()
    {
        Device.Resolver.Resolve(["Lamp", "light", "isOn"]).Value.Should().Be(true);
        Device.Resolver.Resolve(["Lamp", "light", "brightness"]).Value.Should().BeOfType<double>().Which.Should().Be(42);
        Device.Resolver.Resolve(["Lamp", "light", "effect"]).Value.Should().Be("rainbow");
        Device.Resolver.Resolve(["Lamp", "lock", "lockState"]).Value.Should().Be("locked");
        Device.Resolver.Resolve(["Lamp", "lock", "changedBy"]).Value.Should().Be("keypad");
        Device.Resolver.Resolve(["Lamp", "vacuum", "selectedAreas"]).Value
            .Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("kitchen", "hall");
    }

    [Fact]
    public void A_declared_key_the_state_holds_no_value_for_is_not_found()
    {
        Device.Resolver.Resolve(["Bare", "light", "brightness"]).Found.Should().BeFalse();
        Device.Resolver.Resolve(["Lamp", "lock", "lockState"]).Found.Should().BeTrue();
        var held = new HelperDeviceReading(["light.isOn"], new Dictionary<string, CanonicalCapabilityStateValue?>(), null);
        HelperDeviceNamespaces.Device(new Dictionary<string, HelperDeviceReading> { ["Held"] = held })
            .Resolver.Resolve(["Held", "light", "isOn"]).Found.Should().BeFalse();
    }

    [Fact]
    public void A_typed_read_evaluates_in_arithmetic_and_comparison()
    {
        Evaluate("${device.Lamp.light.brightness} + 1").Should().Be(43d);
        Evaluate("${device.Lamp.light.isOn} && ${device.Lamp.light.brightness} > 40").Should().Be(true);
        Evaluate("${device.Lamp.lock.lockState} == \"locked\"").Should().Be(true);
    }

    [Fact]
    public void A_declared_key_without_a_value_fails_the_read_as_value_absent()
    {
        var act = () => Evaluate("${device.Bare.light.brightness} + 1");

        act.Should().Throw<ExpressionEvaluationException>().Which.Category.Should().Be("value-absent");
    }

    [Fact]
    public void A_value_off_the_term_of_its_key_fails_the_read()
    {
        var off = new HelperDeviceReading(["light.brightness", "light.isOn"], new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["light.brightness"] = Number(double.NaN),
            ["light.isOn"] = Number(1),
        }, null);
        var readings = new Dictionary<string, HelperDeviceReading> { ["Off"] = off };
        var device = HelperDeviceNamespaces.Device(readings);
        var typing = new ExpressionTypingScope.Builder().Namespace(device).Build();
        var evaluation = new ExpressionEvaluationScope.Builder().Namespace(device).Build();

        foreach (var read in new[] { "${device.Off.light.brightness}", "${device.Off.light.isOn}" })
        {
            var typed = ExpressionTyper.Type(read, typing);
            var act = () => TypedExpressionEvaluator.Evaluate(typed.Tree!, evaluation);

            act.Should().Throw<ExpressionEvaluationException>(read).Which.Category.Should().Be("narrowing");
        }
    }

    [Theory]
    [InlineData("${device.Lamp.light.color}")]
    [InlineData("${device.Lamp.switch.channels}")]
    [InlineData("${device.Lamp.light.nonsense}")]
    [InlineData("${device.Hall.light.isOn}")]
    [InlineData("${device.Lamp.temperature}")]
    public void A_refused_path_does_not_type(string expression) =>
        ExpressionTyper.Type(expression, TypingScope()).Tree.Should().BeNull();

    [Fact]
    public void The_raw_payload_is_Json_read_only_through_jsonPath()
    {
        Raw.StaticCheck.CheckWithKeyType(["Lamp"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Json?"));
        ((JsonElement)Raw.Resolver.Resolve(["Lamp"]).Value!).GetProperty("temp").GetDouble().Should().Be(21.5);

        Evaluate("jsonPath(${deviceRaw.Lamp}, \"$.temp\", \"Number\") * 2").Should().Be(43d);
        ExpressionTyper.Type("${deviceRaw.Lamp}", TypingScope()).Tree.Should().BeNull();
        ExpressionTyper.Type("${deviceRaw.Lamp.temp}", TypingScope()).Tree.Should().BeNull();
    }

    [Fact]
    public void A_device_with_no_payload_reads_null_raw()
    {
        Raw.StaticCheck.CheckWithKeyType(["Bare"]).Should().Be(new NamespacePathCheckAnswer(NamespacePathCheck.Yes, "Json?"));
        var read = Raw.Resolver.Resolve(["Bare"]);

        read.Found.Should().BeTrue();
        read.Value.Should().BeNull();
        Evaluate("jsonPath(${deviceRaw.Bare}, \"$.temp\", \"Number?\")").Should().BeNull();
    }

    [Fact]
    public void A_JSON_null_payload_reads_null_raw()
    {
        var nullPayload = new HelperDeviceReading([], new Dictionary<string, CanonicalCapabilityStateValue?>(), JsonSerializer.SerializeToElement<string?>(null));
        var raw = HelperDeviceNamespaces.Raw(new Dictionary<string, HelperDeviceReading> { ["Nil"] = nullPayload });

        raw.Resolver.Resolve(["Nil"]).Should().Match<ResolveResult>(r => r.Found && r.Value == null);
    }
}
