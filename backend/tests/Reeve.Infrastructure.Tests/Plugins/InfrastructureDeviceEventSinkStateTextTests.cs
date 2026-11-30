using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkStateTextTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 19, 10, 0, 0, TimeSpan.Zero);

    private static LightDevice Light(ColorValue? color = null) =>
        new(Guid.NewGuid(), "light-1", "Lamp", Online: true, At, IsOn: true, Brightness: 128, Color: color);

    [Fact]
    public void A_raw_state_with_a_nul_escape_is_refused()
    {
        InfrastructureDeviceEventSink.TryPrepareStateText("""{"name":"a\u0000b"}""", null, out _, out var refusal).Should().BeFalse();
        refusal.Should().NotBeEmpty();
    }

    [Fact]
    public void A_typed_state_with_a_nul_in_a_string_is_refused()
    {
        var device = Light() with { FriendlyName = "Lamp\0" };

        InfrastructureDeviceEventSink.TryPrepareStateText("""{"on":true}""", device, out var typed, out var refusal).Should().BeFalse();
        typed.Should().BeNull();
        refusal.Should().NotBeEmpty();
    }

    [Fact]
    public void A_non_finite_number_is_refused_instead_of_throwing()
    {
        var device = Light(new ColorValue(1, 2, 3, ColorModel.HueSaturation, Hue: double.NaN));

        InfrastructureDeviceEventSink.TryPrepareStateText("""{"on":true}""", device, out var typed, out var refusal).Should().BeFalse();
        typed.Should().BeNull();
        refusal.Should().NotBeEmpty();
    }

    [Fact]
    public void A_backslash_followed_by_the_text_u0000_is_a_legitimate_string()
    {
        InfrastructureDeviceEventSink.TryPrepareStateText("""{"path":"a\\u0000b"}""", Light(), out var typed, out _).Should().BeTrue();
        typed.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("""{"name":"a\ud800b"}""", false)]
    [InlineData("""{"name":"a\udc00b"}""", false)]
    [InlineData("""{"name":"a\ud800A"}""", false)]
    [InlineData("""{"name":"a😀b"}""", true)]
    [InlineData("""{"name":"\\\u0000"}""", false)]
    [InlineData("""{"name":"\\u0000"}""", true)]
    public void A_lone_surrogate_escape_is_refused_and_a_valid_pair_is_stored(string raw, bool stored)
    {
        InfrastructureDeviceEventSink.TryPrepareStateText(raw, null, out _, out _).Should().Be(stored);
    }

    private sealed record PluginOwnDevice(Guid Id, string SourceId, string FriendlyName, bool Online, DateTimeOffset? LastUpdateUtc)
        : CanonicalDevice(Id, SourceId, FriendlyName, DeviceType.Light, Online, LastUpdateUtc);

    [Fact]
    public void A_canonical_state_of_a_type_outside_the_contracts_is_refused()
    {
        var device = new PluginOwnDevice(Guid.NewGuid(), "light-1", "Lamp", Online: true, At);

        InfrastructureDeviceEventSink.TryPrepareStateText("""{"on":true}""", device, out var typed, out var refusal).Should().BeFalse();
        typed.Should().BeNull();
        refusal.Should().Contain(nameof(PluginOwnDevice));
    }

    [Fact]
    public void An_ordinary_state_is_prepared_with_its_typed_text()
    {
        InfrastructureDeviceEventSink.TryPrepareStateText("""{"on":true}""", Light(), out var typed, out var refusal).Should().BeTrue();
        typed.Should().Contain("brightness");
        refusal.Should().BeEmpty();
    }

    [Theory]
    [InlineData("<s:Envelope><s:Body><GetVolumeResponse><CurrentVolume>12</CurrentVolume></GetVolumeResponse></s:Body></s:Envelope>")]
    [InlineData("plain text")]
    [InlineData("""{"name":"a\u0000b"}""")]
    public void A_canonical_state_keeps_applying_when_its_vendor_payload_is_not_a_storable_json_document(string vendorPayload)
    {
        InfrastructureDeviceEventSink.ReadRawState(vendorPayload, hasCanonicalState: true, out var rawForDb, out var element)
            .Should().Be(InfrastructureDeviceEventSink.RawStateRead.VendorPayloadDiscarded);
        rawForDb.Should().BeNull();
        element.Should().BeNull();
    }

    [Fact]
    public void A_canonical_state_keeps_a_json_vendor_payload()
    {
        InfrastructureDeviceEventSink.ReadRawState("""{"volume":12}""", hasCanonicalState: true, out var rawForDb, out var element)
            .Should().Be(InfrastructureDeviceEventSink.RawStateRead.Read);
        rawForDb.Should().Be("""{"volume":12}""");
        element!.Value.GetProperty("volume").GetInt32().Should().Be(12);
    }

    [Fact]
    public void A_raw_state_that_is_not_json_is_refused()
    {
        InfrastructureDeviceEventSink.ReadRawState("<xml/>", hasCanonicalState: false, out var rawForDb, out _)
            .Should().Be(InfrastructureDeviceEventSink.RawStateRead.Refused);
        rawForDb.Should().BeNull();
    }
}
