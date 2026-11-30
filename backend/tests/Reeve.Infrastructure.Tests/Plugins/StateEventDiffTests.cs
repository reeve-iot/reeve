using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class StateEventDiffTests
{
    private static CanonicalCapabilityStateValue Toggle(bool value) => new(CapabilityKind.Toggle, Toggle: value);

    private static CanonicalCapabilityStateValue Enum(string value) => new(CapabilityKind.Enum, Text: value);

    private static CanonicalCapabilityStateValue OpenEnum(string value) => new(CapabilityKind.OpenEnum, Text: value);

    private static Dictionary<string, CanonicalCapabilityStateValue?> Map(params (string Key, CanonicalCapabilityStateValue? Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);

    [Fact]
    public void A_toggle_that_flipped_is_one_change_worded_true_and_false()
    {
        var diff = StateEventDiff.Between(Map(("light.isOn", Toggle(false))), Map(("light.isOn", Toggle(true))));

        diff.Changes.Should().Equal(new StateChange("light.isOn", "false", "true"));
        diff.Refused.Should().BeEmpty();
    }

    [Fact]
    public void An_enum_and_an_open_enum_that_changed_carry_their_tokens()
    {
        var previous = Map(("climate.mode", Enum("heat")), ("light.effect", OpenEnum("rainbow")));
        var current = Map(("climate.mode", Enum("cool")), ("light.effect", OpenEnum("pulse")));

        StateEventDiff.Between(previous, current).Changes.Should().BeEquivalentTo(new[]
        {
            new StateChange("climate.mode", "heat", "cool"),
            new StateChange("light.effect", "rainbow", "pulse"),
        });
    }

    [Fact]
    public void Equal_values_change_nothing()
    {
        var map = Map(("light.isOn", Toggle(true)), ("climate.mode", Enum("heat")), ("light.effect", OpenEnum("rainbow")));

        StateEventDiff.Between(map, Map(("light.isOn", Toggle(true)), ("climate.mode", Enum("heat")), ("light.effect", OpenEnum("rainbow"))))
            .Changes.Should().BeEmpty();
    }

    [Fact]
    public void An_enum_token_differing_only_in_case_is_a_change()
    {
        StateEventDiff.Between(Map(("climate.mode", Enum("Heat"))), Map(("climate.mode", Enum("heat"))))
            .Changes.Should().ContainSingle();
    }

    [Fact]
    public void A_number_text_color_or_token_set_that_changed_is_not_a_state_event()
    {
        var previous = Map(
            ("light.brightness", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 10)),
            ("media.title", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "a")),
            ("light.color", new CanonicalCapabilityStateValue(CapabilityKind.Color)),
            ("vacuum.selectedAreas", new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = ["a"] }));
        var current = Map(
            ("light.brightness", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 90)),
            ("media.title", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "b")),
            ("light.color", new CanonicalCapabilityStateValue(CapabilityKind.Color)),
            ("vacuum.selectedAreas", new CanonicalCapabilityStateValue(CapabilityKind.TokenSet) { Tokens = ["b"] }));

        StateEventDiff.Between(previous, current).Changes.Should().BeEmpty();
    }

    [Fact]
    public void A_gang_of_a_channel_capability_is_its_own_key()
    {
        var previous = Map(("outlet.channels", null), ("outlet.channels[0].isOn", Toggle(true)), ("outlet.channels[1].isOn", Toggle(false)));
        var current = Map(("outlet.channels", null), ("outlet.channels[0].isOn", Toggle(true)), ("outlet.channels[1].isOn", Toggle(true)));

        StateEventDiff.Between(previous, current).Changes.Should().Equal(new StateChange("outlet.channels[1].isOn", "false", "true"));
    }

    [Fact]
    public void A_key_absent_or_valueless_on_either_side_is_not_a_change()
    {
        var previous = Map(("light.isOn", Toggle(true)), ("climate.mode", null), ("light.effect", OpenEnum("rainbow")));
        var current = Map(("light.isOn", null), ("climate.mode", Enum("heat")), ("switch.childLock", Enum("locked")));

        StateEventDiff.Between(previous, current).Changes.Should().BeEmpty();
    }

    [Fact]
    public void A_key_whose_kind_differs_between_the_sides_is_not_a_change()
    {
        StateEventDiff.Between(Map(("x.mode", Enum("a"))), Map(("x.mode", OpenEnum("b")))).Changes.Should().BeEmpty();
    }

    [Fact]
    public void An_enum_without_a_token_is_valueless()
    {
        var valueless = new CanonicalCapabilityStateValue(CapabilityKind.Enum);

        StateEventDiff.Between(Map(("climate.mode", valueless)), Map(("climate.mode", Enum("heat")))).Changes.Should().BeEmpty();
    }

    [Fact]
    public void A_value_over_the_column_limit_drops_only_its_own_change()
    {
        var long500 = new string('x', 501);
        var previous = Map(("light.effect", OpenEnum("a")), ("light.isOn", Toggle(false)));
        var current = Map(("light.effect", OpenEnum(long500)), ("light.isOn", Toggle(true)));

        var diff = StateEventDiff.Between(previous, current);

        diff.Changes.Should().Equal(new StateChange("light.isOn", "false", "true"));
        diff.Refused.Should().ContainSingle().Which.Key.Should().Be("light.effect");
    }

    [Fact]
    public void A_previous_value_over_the_column_limit_is_refused_too()
    {
        var diff = StateEventDiff.Between(Map(("light.effect", OpenEnum(new string('x', 501)))), Map(("light.effect", OpenEnum("a"))));

        diff.Changes.Should().BeEmpty();
        diff.Refused.Should().ContainSingle();
    }

    [Fact]
    public void A_key_over_the_column_limit_is_refused()
    {
        var key = new string('k', DeviceStateEvent.MaxStatePropertyLength + 1);

        var diff = StateEventDiff.Between(Map((key, Toggle(false))), Map((key, Toggle(true))));

        diff.Changes.Should().BeEmpty();
        diff.Refused.Should().ContainSingle();
    }

    [Fact]
    public void A_key_exactly_at_the_column_limit_is_kept()
    {
        var key = new string('k', DeviceStateEvent.MaxStatePropertyLength);

        var diff = StateEventDiff.Between(Map((key, Toggle(false))), Map((key, Toggle(true))));

        diff.Changes.Should().ContainSingle().Which.Key.Should().Be(key);
        diff.Refused.Should().BeEmpty();
    }

    [Fact]
    public void A_value_exactly_at_the_column_limit_is_kept()
    {
        var token = new string('x', 500);

        StateEventDiff.Between(Map(("light.effect", OpenEnum("a"))), Map(("light.effect", OpenEnum(token))))
            .Changes.Should().ContainSingle().Which.Current.Should().Be(token);
    }

    [Fact]
    public void A_map_with_a_toggle_or_enum_value_holds_something_to_record_and_a_number_only_map_does_not()
    {
        StateEventDiff.HoldsRecordableValue(Map(("light.brightness", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 1)), ("light.isOn", Toggle(true))))
            .Should().BeTrue();
        StateEventDiff.HoldsRecordableValue(Map(("light.effect", OpenEnum("a")))).Should().BeTrue();
        StateEventDiff.HoldsRecordableValue(Map(("light.brightness", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 1)), ("light.isOn", null)))
            .Should().BeFalse();
    }
}
