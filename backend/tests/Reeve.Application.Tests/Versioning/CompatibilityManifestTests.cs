using AwesomeAssertions;
using Reeve.Application.Versioning;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

public class CompatibilityManifestTests
{
    [Fact]
    public void Reads_canonical_compatibility_block()
    {
        var range = CompatibilityManifest.FromJson(
            """{ "name": "x", "compatibility": { "minAppVersion": "1.0.0", "maxAppVersion": "2.0.0" } }""");

        range.IsConstrained.Should().BeTrue();
        range.MinInclusive.Should().Be(new SemVer(1, 0, 0));
        range.MaxExclusive.Should().Be(new SemVer(2, 0, 0));
    }

    [Fact]
    public void Reads_the_flat_min_backend_version_when_there_is_no_compatibility_block()
    {
        var range = CompatibilityManifest.FromJson("""{ "minBackendVersion": "1.2.0" }""");
        range.MinInclusive.Should().Be(new SemVer(1, 2, 0));
        range.MaxExclusive.Should().BeNull();
    }

    [Fact]
    public void Compatibility_block_wins_over_the_flat_min_backend_version()
    {
        var range = CompatibilityManifest.FromJson(
            """{ "minBackendVersion": "0.1.0", "compatibility": { "minAppVersion": "1.0.0" } }""");
        range.MinInclusive.Should().Be(new SemVer(1, 0, 0));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{ "name": "x" }""")]
    [InlineData("[]")]
    public void Missing_or_malformed_is_unconstrained(string? json)
    {
        var range = CompatibilityManifest.FromJson(json);
        range.IsConstrained.Should().BeFalse();
    }
}
