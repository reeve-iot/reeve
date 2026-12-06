using AwesomeAssertions;
using Reeve.Discovery.Contracts;
using Reeve.Infrastructure.Discovery;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryCandidateEnvelopeValidatorTests
{
    private readonly DiscoveryCandidateEnvelopeValidator _validator = new();

    [Theory]
    [InlineData("ssdp")]
    [InlineData("usb")]
    [InlineData("ble")]
    [InlineData("dhcp")]
    public void Validate_accepts_known_types(string type)
    {
        var envelope = new DiscoveryCandidateEnvelope(
            Type: type,
            Identifier: "valid-id",
            Metadata: new Dictionary<string, object?>(),
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, reason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeTrue();
        reason.Should().BeNull();
    }

    [Theory]
    [InlineData("snmp")]
    [InlineData("mdns")]
    [InlineData("zigbee")]
    [InlineData("")]
    public void Validate_rejects_unknown_types_with_type_unknown_reason(string type)
    {
        var envelope = new DiscoveryCandidateEnvelope(
            Type: type,
            Identifier: "valid-id",
            Metadata: new Dictionary<string, object?>(),
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, reason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeFalse();
        reason.Should().Be("type_unknown");
    }

    [Fact]
    public void Validate_rejects_empty_identifier()
    {
        var envelope = new DiscoveryCandidateEnvelope(
            Type: "ssdp",
            Identifier: "",
            Metadata: new Dictionary<string, object?>(),
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, reason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeFalse();
        reason.Should().Be("identifier_empty");
    }

    [Fact]
    public void Validate_rejects_identifier_longer_than_256_chars()
    {
        var longId = new string('x', 257);
        var envelope = new DiscoveryCandidateEnvelope(
            Type: "ssdp",
            Identifier: longId,
            Metadata: new Dictionary<string, object?>(),
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, reason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeFalse();
        reason.Should().Be("identifier_too_long");
    }

    [Fact]
    public void Validate_accepts_identifier_of_exactly_256_chars()
    {
        var id256 = new string('a', 256);
        var envelope = new DiscoveryCandidateEnvelope(
            Type: "usb",
            Identifier: id256,
            Metadata: new Dictionary<string, object?>(),
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, _) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeTrue();
    }

    [Fact]
    public void Validate_rejects_metadata_exceeding_4kib()
    {
        var largeValue = new string('v', 4500);
        var envelope = new DiscoveryCandidateEnvelope(
            Type: "dhcp",
            Identifier: "test-id",
            Metadata: new Dictionary<string, object?> { { "big", largeValue } },
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, reason) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeFalse();
        reason.Should().Be("payload_too_large");
    }

    [Fact]
    public void Validate_accepts_metadata_within_4kib()
    {
        var smallValue = new string('v', 100);
        var envelope = new DiscoveryCandidateEnvelope(
            Type: "ble",
            Identifier: "test-hash",
            Metadata: new Dictionary<string, object?> { { "rssi", -70 }, { "name", smallValue } },
            ObservedAtUtc: DateTimeOffset.UtcNow);

        var (isValid, _) = DiscoveryCandidateEnvelopeValidator.Validate(envelope);

        isValid.Should().BeTrue();
    }
}
