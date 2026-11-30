using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Authorization;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class CidrMatcherTests
{
    [Fact]
    public void Parse_ipv4_slash8_returns_correct_network()
    {
        var range = CidrMatcher.Parse("10.0.0.0/8");
        range.PrefixLength.Should().Be(8);
        range.NetworkBytes.Should().Equal(10, 0, 0, 0);
    }

    [Fact]
    public void Parse_ipv4_slash32_host_route()
    {
        var range = CidrMatcher.Parse("127.0.0.1/32");
        range.PrefixLength.Should().Be(32);
        range.NetworkBytes.Should().Equal(127, 0, 0, 1);
    }

    [Fact]
    public void Parse_ipv4_slash0_all()
    {
        var range = CidrMatcher.Parse("0.0.0.0/0");
        range.PrefixLength.Should().Be(0);
    }

    [Fact]
    public void Parse_bare_ipv4_defaults_to_slash32()
    {
        var range = CidrMatcher.Parse("192.168.1.42");
        range.PrefixLength.Should().Be(32);
    }

    [Fact]
    public void Parse_ipv4_normalises_host_bits_to_zero()
    {
        var range = CidrMatcher.Parse("10.1.2.3/8");
        range.NetworkBytes.Should().Equal(10, 0, 0, 0);
    }

    [Fact]
    public void Parse_ipv6_loopback()
    {
        var range = CidrMatcher.Parse("::1/128");
        range.PrefixLength.Should().Be(128);
    }

    [Fact]
    public void Parse_ipv6_all_slash0()
    {
        var range = CidrMatcher.Parse("::/0");
        range.PrefixLength.Should().Be(0);
    }

    [Fact]
    public void Parse_ipv6_link_local()
    {
        var range = CidrMatcher.Parse("fe80::/10");
        range.PrefixLength.Should().Be(10);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-an-ip/24")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/abc")]
    [InlineData("::1/129")]
    public void Parse_malformed_cidr_throws_FormatException(string cidr)
    {
        var act = () => CidrMatcher.Parse(cidr);
        act.Should().Throw<FormatException>();
    }

    [Theory]
    [InlineData("10.0.0.0/8", "10.0.0.1", true)]
    [InlineData("10.0.0.0/8", "10.255.255.255", true)]
    [InlineData("10.0.0.0/8", "11.0.0.0", false)]
    [InlineData("10.0.0.0/8", "9.255.255.255", false)]
    [InlineData("192.168.1.0/24", "192.168.1.200", true)]
    [InlineData("192.168.1.0/24", "192.168.2.1", false)]
    [InlineData("0.0.0.0/0", "1.2.3.4", true)]
    [InlineData("0.0.0.0/0", "255.255.255.255", true)]
    [InlineData("127.0.0.1/32", "127.0.0.1", true)]
    [InlineData("127.0.0.1/32", "127.0.0.2", false)]
    [InlineData("10.0.0.0/8", "10.1.2.3", true)]
    [InlineData("172.16.0.0/12", "172.16.0.1", true)]
    [InlineData("172.16.0.0/12", "172.32.0.1", false)]
    public void Contains_ipv4_in_out_of_range(string cidr, string ip, bool expected)
    {
        var range = CidrMatcher.Parse(cidr);
        var candidate = IPAddress.Parse(ip);
        CidrMatcher.Contains(range, candidate).Should().Be(expected);
    }

    [Theory]
    [InlineData("::/0", "::1", true)]
    [InlineData("::/0", "2001:db8::1", true)]
    [InlineData("::1/128", "::1", true)]
    [InlineData("::1/128", "::2", false)]
    [InlineData("fe80::/10", "fe80::1", true)]
    [InlineData("fe80::/10", "fec0::1", false)]
    [InlineData("2001:db8::/32", "2001:db8::1", true)]
    [InlineData("2001:db8::/32", "2001:db9::1", false)]
    [InlineData("2001:db8::/64", "2001:db8::1", true)]
    [InlineData("2001:db8::/64", "2001:db8:0:1::1", false)]
    public void Contains_ipv6_in_out_of_range(string cidr, string ip, bool expected)
    {
        var range = CidrMatcher.Parse(cidr);
        var candidate = IPAddress.Parse(ip);
        CidrMatcher.Contains(range, candidate).Should().Be(expected);
    }

    [Fact]
    public void Contains_ipv4_mapped_ipv6_matches_ipv4_cidr()
    {
        var range = CidrMatcher.Parse("10.0.0.0/8");
        var mappedAddress = IPAddress.Parse("::ffff:10.0.0.5");
        mappedAddress.IsIPv4MappedToIPv6.Should().BeTrue("test precondition");
        CidrMatcher.Contains(range, mappedAddress).Should().BeTrue(
            "IPv4-mapped IPv6 addresses must match their equivalent IPv4 CIDR range");
    }

    [Fact]
    public void Contains_ipv4_mapped_ipv6_rejected_when_not_in_ipv4_cidr()
    {
        var range = CidrMatcher.Parse("10.0.0.0/8");
        var mappedAddress = IPAddress.Parse("::ffff:192.168.1.1");
        CidrMatcher.Contains(range, mappedAddress).Should().BeFalse(
            "::ffff:192.168.1.1 is outside 10.0.0.0/8");
    }

    [Fact]
    public void Contains_ipv4_mapped_ipv6_slash32_exact_host()
    {
        var range = CidrMatcher.Parse("10.0.0.5/32");
        var mappedMatch = IPAddress.Parse("::ffff:10.0.0.5");
        var mappedNoMatch = IPAddress.Parse("::ffff:10.0.0.6");
        CidrMatcher.Contains(range, mappedMatch).Should().BeTrue();
        CidrMatcher.Contains(range, mappedNoMatch).Should().BeFalse();
    }

    [Fact]
    public void Contains_ipv4_mapped_ipv6_against_ipv6_cidr_does_not_match()
    {
        var range = CidrMatcher.Parse("::/0");
        var mapped = IPAddress.Parse("::ffff:10.0.0.1");
        CidrMatcher.Contains(range, mapped).Should().BeFalse(
            "after unwrapping, the IPv4 address family does not match the IPv6 CIDR family");
    }

    [Fact]
    public void ContainsAny_returns_true_when_one_range_matches()
    {
        var ranges = CidrMatcher.ParseAll(new[] { "192.168.0.0/16", "10.0.0.0/8" });
        CidrMatcher.ContainsAny(ranges, IPAddress.Parse("10.5.5.5")).Should().BeTrue();
    }

    [Fact]
    public void ContainsAny_returns_false_when_no_range_matches()
    {
        var ranges = CidrMatcher.ParseAll(new[] { "192.168.0.0/16", "10.0.0.0/8" });
        CidrMatcher.ContainsAny(ranges, IPAddress.Parse("172.16.0.1")).Should().BeFalse();
    }

    [Fact]
    public void ContainsAny_empty_list_never_matches()
    {
        CidrMatcher.ContainsAny(Array.Empty<CidrMatcher.CidrRange>(), IPAddress.Parse("1.2.3.4")).Should().BeFalse();
    }

    [Fact]
    public void ParseAll_throws_on_malformed_entry()
    {
        var act = () => CidrMatcher.ParseAll(new[] { "10.0.0.0/8", "not-valid/24", "192.168.0.0/16" });
        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void ParseAll_succeeds_when_all_entries_valid()
    {
        var ranges = CidrMatcher.ParseAll(new[] { "10.0.0.0/8", "192.168.0.0/16", "::1/128" });
        ranges.Should().HaveCount(3);
    }

    [Fact]
    public void Contains_null_range_throws()
    {
        var act = () => CidrMatcher.Contains(null!, IPAddress.Parse("10.0.0.1"));
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Contains_null_candidate_throws()
    {
        var range = CidrMatcher.Parse("10.0.0.0/8");
        var act = () => CidrMatcher.Contains(range, null!);
        act.Should().Throw<ArgumentNullException>();
    }
}
