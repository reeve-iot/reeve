using AwesomeAssertions;
using Reeve.Application.Versioning;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

public class SemVerTests
{
    [Theory]
    [InlineData("1.2.3", 1, 2, 3)]
    [InlineData("v1.2.3", 1, 2, 3)]
    [InlineData("V10.0.0", 10, 0, 0)]
    [InlineData("1.2.3+abc1234", 1, 2, 3)]
    [InlineData("1.0", 1, 0, 0)]
    [InlineData("2", 2, 0, 0)]
    [InlineData("1.4.2+build.5", 1, 4, 2)]
    public void TryParse_parses_core_triple(string input, int major, int minor, int patch)
    {
        SemVer.TryParse(input, out var v).Should().BeTrue();
        v.Major.Should().Be(major);
        v.Minor.Should().Be(minor);
        v.Patch.Should().Be(patch);
    }

    [Theory]
    [InlineData("1.2.3-rc.1", "rc.1")]
    [InlineData("1.0.0-alpha", "alpha")]
    public void TryParse_extracts_prerelease(string input, string prerelease)
    {
        SemVer.TryParse(input, out var v).Should().BeTrue();
        v.Prerelease.Should().Be(prerelease);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not-a-version")]
    [InlineData("1.2.3.4")]
    [InlineData("abc")]
    public void TryParse_rejects_invalid(string? input)
    {
        SemVer.TryParse(input, out _).Should().BeFalse();
    }

    [Fact]
    public void Compare_orders_by_core_then_prerelease()
    {
        SemVer.TryParse("1.0.0", out var a);
        SemVer.TryParse("2.0.0", out var b);
        (a < b).Should().BeTrue();
        (b > a).Should().BeTrue();

        SemVer.TryParse("1.0.0-rc.1", out var pre);
        SemVer.TryParse("1.0.0", out var rel);
        (pre < rel).Should().BeTrue("a prerelease has lower precedence than its release");

        SemVer.TryParse("1.2.0", out var c1);
        SemVer.TryParse("1.2.0", out var c2);
        (c1 >= c2).Should().BeTrue();
        (c1 <= c2).Should().BeTrue();
    }
}
