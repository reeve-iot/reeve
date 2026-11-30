using System.Text.Json;
using AwesomeAssertions;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Xunit;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Automations;

public sealed class PropertyTargetsTests
{
    private static readonly Guid DeviceId = Guid.Parse("3f2b8c1e-9d4a-4b7e-8a61-0c5d2e7f9a10");

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void The_object_reads_as_its_device_and_key_and_writes_back_as_the_same_object()
    {
        var json = $$"""{"deviceId":"{{DeviceId:D}}","key":"light.isOn"}""";

        var read = JsonSerializer.Deserialize(json, PropertyTargets.JsonTypeInfo);
        read.Should().Be(new PropertyRef(DeviceId, "light.isOn"));

        JsonSerializer.Serialize(read!, PropertyTargets.JsonTypeInfo).Should().Be(json);
        PropertyTargets.TryRead(Json(json), out var target).Should().BeTrue();
        target.Should().Be(read);
    }

    [Fact]
    public void The_writer_spells_the_id_in_lower_case_D_format()
    {
        var written = PropertyTargets.ToJson(new PropertyRef(DeviceId, "light.brightness"));

        written.GetProperty("deviceId").GetString().Should().Be(DeviceId.ToString("D").ToLowerInvariant());
        written.GetProperty("key").GetString().Should().Be("light.brightness");
        written.EnumerateObject().Select(m => m.Name).Should().Equal("deviceId", "key");
    }

    public static TheoryData<string> Malformed() =>
    [
        "{}",
        $$"""{"deviceId":"{{DeviceId:D}}"}""",
        """{"key":"light.isOn"}""",
        $$"""{"deviceId":"{{DeviceId:D}}","key":"light.isOn","label":"Lamp"}""",
        $$"""{"deviceId":"{{DeviceId:D}}","key":"light.isOn","deviceId":"{{DeviceId:D}}"}""",
        $$"""{"deviceId":"{{DeviceId:D}}","key":"light.isOn","key":"light.brightness"}""",
        $$"""{"DeviceId":"{{DeviceId:D}}","key":"light.isOn"}""",
        """{"deviceId":42,"key":"light.isOn"}""",
        """{"deviceId":null,"key":"light.isOn"}""",
        $$"""{"deviceId":"{{DeviceId:N}}","key":"light.isOn"}""",
        $$"""{"deviceId":"{{DeviceId:B}}","key":"light.isOn"}""",
        """{"deviceId":"not-a-guid","key":"light.isOn"}""",
        $$"""{"deviceId":"{{DeviceId:D}}","key":7}""",
        $$"""{"deviceId":"{{DeviceId:D}}","key":null}""",
        $$"""{"deviceId":"{{DeviceId:D}}","key":["light.isOn"]}""",
        $$"""["{{DeviceId:D}}","light.isOn"]""",
        $"\"{DeviceId:D}\"",
        "null",
    ];

    [Theory]
    [MemberData(nameof(Malformed))]
    public void Anything_but_exactly_the_two_string_members_is_refused(string json)
    {
        PropertyTargets.TryRead(Json(json), out var target, out var refusal).Should().BeFalse();
        target.Should().BeNull();
        refusal.Should().NotBeNullOrWhiteSpace();
    }

    [Theory]
    [MemberData(nameof(Malformed))]
    public void The_JSON_type_info_reads_no_malformed_target(string json)
    {
        ReadsWithTypeInfo(json).Should().BeNull();
    }

    private static PropertyRef? ReadsWithTypeInfo(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, PropertyTargets.JsonTypeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [Theory]
    [InlineData("light.isOn", DeviceType.Light, CapabilityKind.Toggle, "Boolean")]
    [InlineData("light.brightness", DeviceType.Light, CapabilityKind.Number, "Number")]
    [InlineData("lock.lockState", DeviceType.Lock, CapabilityKind.Enum, "String")]
    [InlineData("coordinator.firmwareVersion", DeviceType.Coordinator, CapabilityKind.Text, "String")]
    [InlineData("light.effect", DeviceType.Light, CapabilityKind.OpenEnum, "String")]
    [InlineData("vacuum.selectedAreas", DeviceType.Vacuum, CapabilityKind.TokenSet, "Collection<String>")]
    [InlineData("camera.hdrMode", DeviceType.Camera, CapabilityKind.Toggle, "Boolean")]
    [InlineData("switch.channels[1].isOn", DeviceType.Switch, CapabilityKind.Toggle, "Boolean")]
    [InlineData("outlet.channels[0].isOn", DeviceType.Outlet, CapabilityKind.Toggle, "Boolean")]
    [InlineData("switch.channels[12].isOn", DeviceType.Switch, CapabilityKind.Toggle, "Boolean")]
    public void A_key_resolves_to_its_owning_type_kind_and_term(string key, DeviceType type, CapabilityKind kind, string term)
    {
        PropertyTargets.TryResolveKey(key, out var entry).Should().BeTrue();

        entry.Should().Be(new PropertyKeyEntry(key, type, kind, term));
    }

    [Theory]
    [InlineData("light.color")]
    [InlineData("switch.channels")]
    [InlineData("outlet.channels")]
    [InlineData("scenecontroller.channels")]
    [InlineData("scenecontroller.channels[1].isOn")]
    [InlineData("light.channels[1].isOn")]
    [InlineData("switch.channels[01].isOn")]
    [InlineData("switch.channels[1].label")]
    [InlineData("light.nonexistent")]
    [InlineData("Light.isOn")]
    [InlineData("")]
    public void A_key_that_gives_no_term_is_refused(string key)
    {
        PropertyTargets.TryResolveKey(key, out var entry).Should().BeFalse();
        entry.Should().BeNull();
    }

    [Fact]
    public void Every_term_a_key_gives_is_an_argument_the_constructor_admits()
    {
        foreach (var kind in Enum.GetValues<CapabilityKind>())
        {
            if (PropertyTargets.TermOf(kind) is { } term)
                PropertyTargets.AllowedArguments.Should().Contain(term);
        }
    }

    [Theory]
    [InlineData("Boolean")]
    [InlineData("Number")]
    [InlineData("String")]
    [InlineData("Collection<String>")]
    public void The_argument_reads_back_out_of_the_spelled_term_and_its_nullable_form(string argument)
    {
        PropertyTargets.TryReadArgument(PropertyTargets.PropertyTerm(argument), out var read).Should().BeTrue();
        read.Should().Be(argument);

        PropertyTargets.TryReadArgument(PropertyTargets.PropertyTerm(argument) + "?", out var nullable).Should().BeTrue();
        nullable.Should().Be(argument);
    }

    [Theory]
    [InlineData("Boolean")]
    [InlineData("Collection<String>")]
    [InlineData("Device")]
    [InlineData("Property")]
    [InlineData("Property<")]
    public void A_term_that_is_not_a_property_term_has_no_argument(string term)
    {
        PropertyTargets.TryReadArgument(term, out var argument).Should().BeFalse();
        argument.Should().BeNull();
    }

    public static TheoryData<CanonicalCapabilityStateValue, object> Values() => new()
    {
        { new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true), true },
        { new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5), 21.5d },
        { new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "locked"), "locked" },
        { new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "1.2.3"), "1.2.3" },
        { new CanonicalCapabilityStateValue(CapabilityKind.OpenEnum, Text: "rainbow"), "rainbow" },
    };

    [Theory]
    [MemberData(nameof(Values))]
    public void A_state_value_becomes_the_CLR_value_of_its_term(CanonicalCapabilityStateValue value, object expected)
    {
        PropertyValues.TryToClr(value, out var clr).Should().BeTrue();

        clr.Should().Be(expected);
        clr!.GetType().Should().Be(expected.GetType());
    }

    [Fact]
    public void A_token_set_becomes_a_string_list_of_its_tokens_including_the_empty_set()
    {
        PropertyValues.TryToClr(new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = ["Kitchen", "Hall"] }, out var tokens)
            .Should().BeTrue();
        tokens.Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().Equal("Kitchen", "Hall");

        PropertyValues.TryToClr(new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = [] }, out var empty).Should().BeTrue();
        empty.Should().BeAssignableTo<IReadOnlyList<string>>().Which.Should().BeEmpty();
    }

    public static TheoryData<CanonicalCapabilityStateValue?> NoValues() => new()
    {
        null,
        new CanonicalCapabilityStateValue(CapabilityKind.Toggle),
        new CanonicalCapabilityStateValue(CapabilityKind.Enum),
        new CanonicalCapabilityStateValue(CapabilityKind.TokenSet),
        new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: new ColorValue(1, 2, 3)),
        new CanonicalCapabilityStateValue(CapabilityKind.Channel),
    };

    [Theory]
    [MemberData(nameof(NoValues))]
    public void An_absent_or_structured_value_is_no_value(CanonicalCapabilityStateValue? value)
    {
        PropertyValues.TryToClr(value, out var clr).Should().BeFalse();
        clr.Should().BeNull();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void A_non_finite_number_is_handed_on_for_the_gate_to_refuse(double number)
    {
        PropertyValues.TryToClr(new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: number), out var clr).Should().BeTrue();
        clr.Should().Be(number);
    }
}
