using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginSigningKeyFingerprintTests
{
    private const string ProjectKey = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";
    private const string ProjectFingerprint =
        "SHA256:ec63b8d4e789af9258bffab05315ed1e3b9c6c19887061bb67d8f56b252ba91a";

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
    public void Returns_null_for_anything_that_is_not_a_32_byte_key(string? input)
    {
        PluginSigningKeyFingerprint.Compute(input).Should().BeNull(
            "a fingerprint must never be invented for a value that cannot be a key — the UI shows it " +
            "as the basis of a trust decision");
    }
}
