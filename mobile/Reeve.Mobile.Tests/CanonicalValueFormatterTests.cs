using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.ViewModels.Controls;

namespace Reeve.Mobile.Tests;

public sealed class CanonicalValueFormatterTests
{
    [Fact]
    public void EveryUnitTheCatalogActuallyUsesIsMapped()
    {
        var unmapped = canonicalCapabilityCatalogUnits()
            .Where(unit => !CanonicalValueFormatter.IsMappedUnit(unit))
            .ToArray();

        unmapped.Should().BeEmpty();
    }

    private static IEnumerable<string> canonicalCapabilityCatalogUnits()
        => CanonicalCapabilityCatalog.All.Values
            .SelectMany(descriptors => descriptors)
            .Select(descriptor => descriptor.Unit)
            .Where(unit => !string.IsNullOrEmpty(unit))
            .Distinct()!;

    private static Dictionary<string, CanonicalCapabilityStateValue?> State(string key, CanonicalCapabilityStateValue? value)
        => new() { [key] = value };

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("percent", "%")]
    [InlineData("kelvin", "K")]
    [InlineData("watt_hour", "Wh")]
    [InlineData("second", "s")]
    [InlineData("millivolt", "millivolt")]
    public void Unit_maps_canonical_tokens_to_compact_suffixes(string? unit, string expected)
        => CanonicalValueFormatter.Unit(unit).Should().Be(expected);

    [Fact]
    public void Number_without_unit_is_the_bare_number()
        => CanonicalValueFormatter.Number(75, null).Should().Be("75");

    [Theory]
    [InlineData("system_off", "System off")]
    [InlineData("heat", "Heat")]
    [InlineData("cool", "Cool")]
    [InlineData("auto-mode", "Auto mode")]
    public void Token_prettifies_canonical_enum_tokens(string token, string expected)
        => CanonicalValueFormatter.Token(token, token).Should().Be(expected);

    [Fact]
    public void Token_blank_returns_the_empty_fallback_verbatim()
    {
        CanonicalValueFormatter.Token("   ", "   ").Should().Be("   ");
        CanonicalValueFormatter.Token(null, CanonicalValueFormatter.Missing).Should().Be("—");
    }

    [Theory]
    [InlineData("_")]
    [InlineData("-")]
    [InlineData("__")]
    [InlineData("_-_")]
    public void Token_separator_only_input_returns_the_fallback_without_throwing(string token)
    {
        CanonicalValueFormatter.Token(token, CanonicalValueFormatter.Missing).Should().Be("—");
    }

    [Fact]
    public void Value_open_enum_separator_only_text_is_the_em_dash_not_a_crash()
    {
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.OpenEnum, Text: "-")), "k")
            .Should().Be("—");
    }

    [Fact]
    public void Value_toggle_true_is_On_false_is_Off()
    {
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: true)), "k")
            .Should().Be("On");
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.Toggle, Toggle: false)), "k")
            .Should().Be("Off");
    }

    [Fact]
    public void Value_number_carries_the_unit_suffix()
        => CanonicalValueFormatter.Value(
                State("k", new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5)), "k", "celsius")
            .Should().Be("21.5\u00a0°C");

    [Fact]
    public void Value_enum_is_prettified_with_em_dash_fallback()
    {
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: "system_off")), "k")
            .Should().Be("System off");
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.Enum, Text: null)), "k")
            .Should().Be("—");
    }

    [Fact]
    public void Value_color_is_uppercase_hex()
    {
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: new ColorValue(10, 20, 30))), "k")
            .Should().Be("#0A141E");
        CanonicalValueFormatter.Value(State("k", new CanonicalCapabilityStateValue(CapabilityKind.Color, Color: new ColorValue(255, 128, 0))), "k")
            .Should().Be("#FF8000");
    }

    [Fact]
    public void Value_missing_or_null_state_is_the_em_dash()
    {
        CanonicalValueFormatter.Value(null, "k").Should().Be("—");
        CanonicalValueFormatter.Value(State("k", null), "k").Should().Be("—");
        CanonicalValueFormatter.Value(State("other", new CanonicalCapabilityStateValue(CapabilityKind.Text, Text: "x")), "k").Should().Be("—");
    }

    [Fact]
    public void ApplyState_preserves_a_reading_units_suffix_on_a_live_push()
    {
        var detail = DetailWith(
            new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, Controllable: false, "Temperature", Unit: "celsius"),
            new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["sensor.temperature"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 21.5),
            });
        var sent = new List<DeviceCommandValue>();
        var result = DeviceControlRowBuilder.Build(detail, canControl: true, v => { sent.Add(v); return Task.CompletedTask; });

        var reading = result.Readings.OfType<ReadingControlRow>().Single();
        reading.ValueDisplay.Should().Be("21.5\u00a0°C");

        var live = new Dictionary<string, CanonicalCapabilityStateValue?>
        {
            ["sensor.temperature"] = new CanonicalCapabilityStateValue(CapabilityKind.Number, Number: 22.5),
        };
        DeviceControlRowBuilder.ApplyState(result.Readings, live, AreaNaming.Unlabelled);

        reading.ValueDisplay.Should().Be("22.5\u00a0°C", "the live ApplyState update must keep the unit suffix, not drop it");
    }

    [Fact]
    public void A_chosen_room_set_is_named_rather_than_reported_as_Missing()
    {
        var rows = DeviceControlRowBuilder.Build(
            DetailWith(
                new CapabilityAvailability("vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas"),
                new Dictionary<string, CanonicalCapabilityStateValue?>
                {
                    ["vacuum.selectedAreas"] = new(CapabilityKind.TokenSet) { Tokens = new[] { "Kuchnia", "Salon" } },
                }),
            canControl: true, send: _ => Task.CompletedTask);

        rows.Readings.OfType<ReadingControlRow>().Single(r => r.Key == "vacuum.selectedAreas").ValueDisplay.Should().Be("Kuchnia, Salon");
    }

    [Fact]
    public void An_empty_room_set_reads_as_All_because_that_is_what_it_asks_for()
    {
        var rows = DeviceControlRowBuilder.Build(
            DetailWith(
                new CapabilityAvailability("vacuum.selectedAreas", CapabilityKind.TokenSet, Controllable: true, Label: "Selected areas"),
                new Dictionary<string, CanonicalCapabilityStateValue?>
                {
                    ["vacuum.selectedAreas"] = new(CapabilityKind.TokenSet) { Tokens = Array.Empty<string>() },
                }),
            canControl: true, send: _ => Task.CompletedTask);

        rows.Readings.OfType<ReadingControlRow>().Single(r => r.Key == "vacuum.selectedAreas").ValueDisplay.Should().Be("All");
    }

    private static TypedDeviceDetailResponse DetailWith(
        CapabilityAvailability capability,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state)
    {
        var id = Guid.NewGuid();
        return new TypedDeviceDetailResponse(
            id, $"src-{id:N}", "Test device", DeviceType.Sensor.ToString(), "Online",
            null, "Room", null, null, "Cat",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "Fresh",
            null, true, [],
            new EffectiveDeviceAccessResponse(id, true, true, "role", null),
            [], [],
            new CapabilityAvailabilityDescriptor(DeviceType.Sensor, [capability]),
            state);
    }
}
