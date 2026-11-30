using AwesomeAssertions;
using Reeve.Infrastructure.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Onboarding;

public sealed class NetworkLocationValidatorTests
{
    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.255")]
    [InlineData("169.254.1.1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::abcd:1234:5678:9abc")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a:1::1")]
    [InlineData("::ffff:192.168.1.10")]
    public void Accepts_local_network_addresses(string ip)
        => NetworkLocationValidator.IsPrivateLanAddress(ip).Should().BeTrue($"{ip} is a local-network address");

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("203.0.113.7")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.169.0.1")]
    [InlineData("9.255.255.255")]
    [InlineData("11.0.0.0")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.254")]
    [InlineData("::1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("224.0.0.1")]
    [InlineData("ff02::1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("example.com")]
    [InlineData("http://192.168.1.1/")]
    [InlineData("192.168.1.1:8080")]
    [InlineData("not-an-ip")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_public_loopback_and_arbitrary_addresses(string ip)
        => NetworkLocationValidator.IsPrivateLanAddress(ip).Should().BeFalse($"{ip} is not a local-network device address");

    [Fact]
    public void Rejects_null()
        => NetworkLocationValidator.IsPrivateLanAddress(null).Should().BeFalse();

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("172.16.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("fc00::1")]
    [InlineData("fd12:3456:789a:1::1")]
    [InlineData("::ffff:192.168.1.10")]
    public void Routable_local_addresses_are_reachable_from_the_commissioning_host(string ip)
        => NetworkLocationValidator.IsReachableFromCommissioningHost(ip).Should()
            .BeTrue($"{ip} is routable on the LAN and carries no link scope");

    [Theory]
    [InlineData("fe80::56ef:44ff:fe78:156e%47")]
    [InlineData("fe80::56ef:44ff:fe78:156e")]
    [InlineData("fe80::1")]
    [InlineData("169.254.1.1")]
    [InlineData("192.168.1.10%12")]
    [InlineData("fd12:3456:789a:1::1%eth0")]
    public void Link_scoped_addresses_are_not_reachable_from_the_commissioning_host(string ip)
        => NetworkLocationValidator.IsReachableFromCommissioningHost(ip).Should()
            .BeFalse($"{ip} is only meaningful on the link of whoever resolved it");

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("127.0.0.1")]
    [InlineData("example.com")]
    [InlineData("")]
    [InlineData(null)]
    public void Reachability_never_accepts_what_the_ssrf_gate_rejects(string? ip)
        => NetworkLocationValidator.IsReachableFromCommissioningHost(ip).Should()
            .BeFalse("the reachability check must not become a way around the anti-SSRF gate");
}
