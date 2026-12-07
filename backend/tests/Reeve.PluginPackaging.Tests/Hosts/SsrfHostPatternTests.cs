using Xunit;
using Reeve.PluginPackaging.Hosts;
using AwesomeAssertions;

namespace Reeve.PluginPackaging.Tests.Hosts;

public sealed class SsrfHostPatternParseTests
{
    [Theory]
    [InlineData("example.com",        new[] { "example", "com" }, null)]
    [InlineData("*.example.com",      new[] { "*",  "example", "com" }, null)]
    [InlineData("**.example.com",     new[] { "**", "example", "com" }, null)]
    [InlineData("*.example.com:8080", new[] { "*",  "example", "com" }, 8080)]
    [InlineData("*.example.com:*",    new[] { "*",  "example", "com" }, null)]
    public void TryParse_ValidEntry_LabelsAndPort(string entry, string[] expectedLabels, int? expectedPort)
    {
        var result = SsrfHostPattern.TryParse(entry);

        result.Should().NotBeNull();
        result!.Labels.Should().Equal(expectedLabels);
        result.Port.Should().Be(expectedPort);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("example.**.com")]
    [InlineData("**")]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("**.")]
    [InlineData("bad pattern with spaces/and/path")]
    [InlineData("https://registry.example.com")]
    [InlineData("registry.example.com/v2")]
    [InlineData("registry.example.com/")]
    [InlineData("exa mple.com")]
    [InlineData("user@example.com")]
    [InlineData("example.com?x=1")]
    [InlineData("example.com#top")]
    [InlineData("api.*.example.com")]
    [InlineData("*.*.example.com")]
    [InlineData("example.*")]
    [InlineData("**.**.example.com")]
    [InlineData("api-*.example.com")]
    [InlineData("-api.example.com")]
    [InlineData("api-.example.com")]
    [InlineData("api..example.com")]
    [InlineData(".example.com")]
    [InlineData("example.com..")]
    [InlineData("example.com:")]
    [InlineData("example.com: 80")]
    [InlineData("example.com:+80")]
    [InlineData("example.com:0080x")]
    [InlineData("example.com:0")]
    [InlineData("example.com:65536")]
    [InlineData("example.com:99999999999")]
    [InlineData("b\u00fc cher.example")]
    [InlineData("fd00::20")]
    [InlineData("[fd00::20")]
    [InlineData("[fd00::20]x")]
    [InlineData("[fd00::20]:0")]
    [InlineData("[fd00::20]:")]
    [InlineData("[fe80::1%4]")]
    [InlineData("[192.168.1.20]")]
    [InlineData("[nas.lan]")]
    [InlineData("[]")]
    [InlineData("exa\tmple.com")]
    public void TryParse_InvalidEntry_ReturnsNull(string entry)
    {
        SsrfHostPattern.TryParse(entry).Should().BeNull();
    }

    [Theory]
    [InlineData("registry.example.com")]
    [InlineData("Registry.EXAMPLE.com")]
    [InlineData("a-b.example.com")]
    [InlineData("xn--bcher-kva.example")]
    [InlineData("b\u00fccher.example")]
    [InlineData("my_service")]
    [InlineData("localhost")]
    [InlineData("10.0.0.5")]
    [InlineData("example.com:1")]
    [InlineData("example.com:65535")]
    [InlineData("  example.com  ")]
    [InlineData("[fd00::20]")]
    [InlineData("[fd00::20]:8443")]
    [InlineData("[FD00:0::20]:*")]
    public void TryParse_EntryFollowingTheHostRule_IsAccepted(string entry)
    {
        SsrfHostPattern.TryParse(entry).Should().NotBeNull();
    }

    [Fact]
    public void TryParse_LabelOfSixtyThreeCharactersIsTheLongestAccepted()
    {
        SsrfHostPattern.TryParse(new string('a', 63) + ".example.com").Should().NotBeNull();
        SsrfHostPattern.TryParse(new string('a', 64) + ".example.com").Should().BeNull();
    }

    [Fact]
    public void TryParse_TrailingRootDotMatchesTheNameWithoutIt()
    {
        var pattern = SsrfHostPattern.TryParse("api.example.com.");

        pattern.Should().NotBeNull();
        pattern!.MatchesHost("api.example.com").Should().BeTrue();
    }
}

public sealed class SsrfHostPatternLiteralAndIdnMatchTests
{
    [Theory]
    [InlineData("[fd00::20]", "[fd00::20]", true)]
    [InlineData("[fd00::20]", "fd00::20", true)]
    [InlineData("[FD00:0:0::20]", "[fd00::20]", true)]
    [InlineData("[fd00::20]", "[fd00::21]", false)]
    [InlineData("[::ffff:192.168.1.20]", "[::ffff:192.168.1.20]", true)]
    [InlineData("b\u00fccher.example", "xn--bcher-kva.example", true)]
    [InlineData("xn--bcher-kva.example", "b\u00fccher.example", true)]
    [InlineData("B\u00dcCHER.example", "b\u00fccher.example", true)]
    [InlineData("*.b\u00fccher.example", "api.xn--bcher-kva.example", true)]
    [InlineData("b\u00fccher.example", "bucher.example", false)]
    public void An_address_or_international_name_matches_every_form_a_caller_hands_over(string pattern, string host, bool expected)
    {
        SsrfHostPattern.TryParse(pattern)!.MatchesHost(host).Should().Be(expected);
    }

    [Fact]
    public void A_bracketed_address_with_a_port_matches_only_that_port()
    {
        var pattern = SsrfHostPattern.TryParse("[fd00::20]:8443")!;

        pattern.Matches("[fd00::20]", 8443).Should().BeTrue();
        pattern.Matches("[fd00::20]", 8123).Should().BeFalse();
    }
}

public sealed class SsrfHostPatternMatchHostTests
{
    [Theory]
    [InlineData("*.example.com",  "a.example.com",     true)]
    [InlineData("*.example.com",  "a.b.example.com",   false)]
    [InlineData("*.example.com",  "example.com",       false)]
    [InlineData("**.example.com", "a.example.com",     true)]
    [InlineData("**.example.com", "a.b.example.com",   true)]
    [InlineData("**.example.com", "a.b.c.example.com", true)]
    [InlineData("**.example.com", "example.com",       false)]
    [InlineData("example.com",    "example.com",       true)]
    [InlineData("example.com",    "sub.example.com",   false)]
    [InlineData("*.EXAMPLE.COM",  "a.example.com",     true)]
    public void MatchesHost_ReturnsExpected(string pattern, string host, bool expected)
    {
        SsrfHostPattern.TryParse(pattern)!.MatchesHost(host).Should().Be(expected);
    }
}

public sealed class SsrfHostPatternMatchesTests
{
    [Theory]
    [InlineData("*.example.com:8080", "a.example.com", 8080, true)]
    [InlineData("*.example.com:8080", "a.example.com", 443,  false)]
    [InlineData("*.example.com:*",    "a.example.com", 9999, true)]
    [InlineData("*.example.com",      "a.example.com", 443,  true)]
    [InlineData("*.example.com",      "a.example.com", 9999, true)]
    public void Matches_HostAndPort_ReturnsExpected(string pattern, string host, int port, bool expected)
    {
        SsrfHostPattern.TryParse(pattern)!.Matches(host, port).Should().Be(expected);
    }
}

public sealed class SsrfHostPatternMultiLabelWildcardTests
{
    private static readonly SsrfHostPattern DoubleStarPattern =
        SsrfHostPattern.TryParse("**.example.com")!;

    [Theory]
    [InlineData("api.example.com")]
    [InlineData("api.eu.example.com")]
    [InlineData("api.fe.example.com")]
    public void DoubleStarPattern_matches_one_or_more_leading_labels(string host)
    {
        DoubleStarPattern.Matches(host, 443).Should().BeTrue(
            because: $"**.example.com must admit '{host}'");
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("evil.other.com")]
    public void DoubleStarPattern_does_not_match_outside_the_domain(string host)
    {
        DoubleStarPattern.Matches(host, 443).Should().BeFalse(
            because: $"**.example.com must not admit '{host}'");
    }

    [Fact]
    public void SingleStarPattern_does_NOT_match_two_leading_labels()
    {
        var singleStar = SsrfHostPattern.TryParse("*.example.com")!;
        singleStar.Matches("api.example.com", 443).Should().BeTrue(
            because: "*.example.com matches exactly one leading label");
        singleStar.Matches("api.eu.example.com", 443).Should().BeFalse(
            because: "*.example.com only matches one leading label, not two");
    }
}
