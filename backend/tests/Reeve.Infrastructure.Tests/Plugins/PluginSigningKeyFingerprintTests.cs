using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSigningKeyFingerprintTests
{
    private static readonly string ProjectKey = FillerKey.Of(3);
    private const string ProjectFingerprint =
        "SHA256:ca49f8181b27782feffd3a6e86999634379b497aec506d8462061ee92e6e9ef5";

    [Fact]
    public void Computes_the_sha256_of_the_raw_key_bytes()
    {
        PluginSigningKeyFingerprint.Compute(ProjectKey).Should().Be(ProjectFingerprint);
    }

    [Fact]
    public void Tolerates_surrounding_whitespace()
    {
        PluginSigningKeyFingerprint.Compute($"  {ProjectKey}\n").Should().Be(ProjectFingerprint);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64 at all!!")]
    [InlineData("c2hvcnQ=")]
    public void Returns_null_for_anything_that_is_not_a_1952_byte_key(string? input)
    {
        PluginSigningKeyFingerprint.Compute(input).Should().BeNull(
            "a fingerprint must never be invented for a value that cannot be a key — the UI shows it " +
            "as the basis of a trust decision");
    }
}
