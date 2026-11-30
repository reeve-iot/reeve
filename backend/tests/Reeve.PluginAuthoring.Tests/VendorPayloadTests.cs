using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Inbound;
using Reeve.PluginAuthoring.Units;
using Reeve.PluginAuthoring.Values;

namespace Reeve.PluginAuthoring.Tests;

public sealed class VendorPayloadTests
{
    [Fact]
    public void GetToggle_returns_true_for_state_ON()
    {
        using var owned = VendorPayload.Parse("""{"state":"ON","brightness":128}""");
        owned.Payload.GetToggle("state").Should().Be(true);
    }

    [Fact]
    public void GetToggle_returns_false_for_state_OFF()
    {
        using var owned = VendorPayload.Parse("""{"state":"OFF"}""");
        owned.Payload.GetToggle("state").Should().Be(false);
    }

    [Fact]
    public void GetToggle_returns_true_for_JSON_boolean_true()
    {
        using var owned = VendorPayload.Parse("""{"active":true}""");
        owned.Payload.GetToggle("active").Should().Be(true);
    }

    [Fact]
    public void GetToggle_returns_false_for_JSON_boolean_false()
    {
        using var owned = VendorPayload.Parse("""{"active":false}""");
        owned.Payload.GetToggle("active").Should().Be(false);
    }

    [Fact]
    public void GetToggle_returns_true_for_numeric_nonzero()
    {
        using var owned = VendorPayload.Parse("""{"power":1}""");
        owned.Payload.GetToggle("power").Should().Be(true);
    }

    [Fact]
    public void GetToggle_returns_false_for_numeric_zero()
    {
        using var owned = VendorPayload.Parse("""{"power":0}""");
        owned.Payload.GetToggle("power").Should().Be(false);
    }

    [Fact]
    public void GetToggle_returns_null_when_key_absent()
    {
        using var owned = VendorPayload.Parse("""{"brightness":100}""");
        owned.Payload.GetToggle("state").Should().BeNull(
            because: "absent key must yield null, not a guessed bool");
    }

    [Fact]
    public void GetToggle_returns_null_for_unrecognised_string_value()
    {
        using var owned = VendorPayload.Parse("""{"state":"MAYBE"}""");
        owned.Payload.GetToggle("state").Should().BeNull(
            because: "an unrecognised vendor value must be surfaced as null, never silently mapped");
    }

    [Fact]
    public void GetMapped_returns_canonical_token_for_vendor_lock_state()
    {
        var lockMap = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK",   LockStateTokens.Locked)
            .Map("UNLOCK", LockStateTokens.Unlocked)
            .Build();

        using var owned = VendorPayload.Parse("""{"lock_state":"LOCK"}""");
        var canonical = owned.Payload.GetMapped("lock_state", lockMap);

        canonical.Should().Be(LockStateTokens.Locked,
            because: "GetMapped must route the vendor string through the supplied map");
    }

    [Fact]
    public void GetMapped_returns_null_when_vendor_value_not_in_map()
    {
        var lockMap = EnumTokenMap.Validated(LockStateTokens.All)
            .Map("LOCK", LockStateTokens.Locked)
            .Build();

        using var owned = VendorPayload.Parse("""{"lock_state":"JAMMED_VENDOR"}""");
        var canonical = owned.Payload.GetMapped("lock_state", lockMap);

        canonical.Should().BeNull(
            because: "an unmapped vendor value must yield null, not an invented canonical token");
    }

    [Fact]
    public void GetConverted_converts_mireds_to_kelvin()
    {
        using var owned = VendorPayload.Parse("""{"color_temp":250}""");
        var kelvin = owned.Payload.GetConverted("color_temp", UnitConverters.MiredsToKelvin);

        kelvin.Should().Be(4000,
            because: "250 mireds converts to 4000 K (1e6/250)");
    }

    [Fact]
    public void GetConverted_converts_brightness_to_percent()
    {
        using var owned = VendorPayload.Parse("""{"brightness":254}""");
        var percent = owned.Payload.GetConverted("brightness",
            v => UnitConverters.VendorBrightnessToPercent(v));

        percent.Should().Be(100);
    }

    [Fact]
    public void GetConverted_returns_null_when_key_absent()
    {
        using var owned = VendorPayload.Parse("""{"state":"ON"}""");
        var result = owned.Payload.GetConverted("color_temp", UnitConverters.MiredsToKelvin);

        result.Should().BeNull(
            because: "absent numeric key must produce null, not a default conversion");
    }

    [Fact]
    public void GetDouble_returns_numeric_value_from_JSON_number()
    {
        using var owned = VendorPayload.Parse("""{"brightness":128.5}""");
        owned.Payload.GetDouble("brightness").Should().Be(128.5);
    }

    [Fact]
    public void GetInt_rounds_fractional_json_number_to_nearest_integer()
    {
        using var owned = VendorPayload.Parse("""{"brightness":127.6}""");
        owned.Payload.GetInt("brightness").Should().Be(128,
            because: "128 away-from-zero rounding of 127.6");
    }

    [Fact]
    public void GetDouble_returns_null_when_key_is_absent()
    {
        using var owned = VendorPayload.Parse("""{"state":"ON"}""");
        owned.Payload.GetDouble("brightness").Should().BeNull();
    }

    [Fact]
    public void Has_returns_true_when_key_has_a_value()
    {
        using var owned = VendorPayload.Parse("""{"state":"ON"}""");
        owned.Payload.Has("state").Should().BeTrue();
    }

    [Fact]
    public void Has_returns_false_when_key_is_absent()
    {
        using var owned = VendorPayload.Parse("""{"brightness":100}""");
        owned.Payload.Has("state").Should().BeFalse();
    }

    [Fact]
    public void Has_returns_false_when_value_is_JSON_null()
    {
        using var owned = VendorPayload.Parse("""{"state":null}""");
        owned.Payload.Has("state").Should().BeFalse(
            because: "a JSON null value is treated as absent");
    }

    [Fact]
    public void GetString_returns_string_for_JSON_string_value()
    {
        using var owned = VendorPayload.Parse("""{"state":"ON"}""");
        owned.Payload.GetString("state").Should().Be("ON");
    }

    [Fact]
    public void GetString_coerces_JSON_number_to_string()
    {
        using var owned = VendorPayload.Parse("""{"brightness":128}""");
        owned.Payload.GetString("brightness").Should().Be("128");
    }

    [Fact]
    public void GetString_coerces_JSON_bool_true_to_string()
    {
        using var owned = VendorPayload.Parse("""{"active":true}""");
        owned.Payload.GetString("active").Should().Be("true");
    }

    [Fact]
    public void GetString_returns_null_for_absent_key()
    {
        using var owned = VendorPayload.Parse("""{"brightness":100}""");
        owned.Payload.GetString("state").Should().BeNull();
    }

    [Fact]
    public void IsObject_is_true_for_a_JSON_object_payload()
    {
        using var owned = VendorPayload.Parse("""{"state":"ON"}""");
        owned.Payload.IsObject.Should().BeTrue();
    }

    [Fact]
    public void IsObject_is_false_for_a_JSON_array_payload()
    {
        using var owned = VendorPayload.Parse("""[1,2,3]""");
        owned.Payload.IsObject.Should().BeFalse(
            because: "a JSON array is not an object; reads on a non-object payload must fail safely");
    }
}
