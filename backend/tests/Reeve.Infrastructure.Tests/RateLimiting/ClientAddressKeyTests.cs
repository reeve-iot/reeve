using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.RateLimiting;

namespace Reeve.Infrastructure.Tests.RateLimiting;

public sealed class ClientAddressKeyTests
{
    [Fact]
    public void Two_IPv4_addresses_count_apart()
    {
        ClientAddressKey.From(IPAddress.Parse("203.0.113.7"))
            .Should().NotBe(ClientAddressKey.From(IPAddress.Parse("203.0.113.8")));
    }

    [Fact]
    public void An_IPv4_mapped_IPv6_address_counts_as_its_IPv4_address()
    {
        ClientAddressKey.From(IPAddress.Parse("::ffff:203.0.113.7"))
            .Should().Be(ClientAddressKey.From(IPAddress.Parse("203.0.113.7")));
    }

    [Fact]
    public void Addresses_inside_one_IPv6_64_count_together()
    {
        ClientAddressKey.From(IPAddress.Parse("2001:db8:1:2::1"))
            .Should().Be(ClientAddressKey.From(IPAddress.Parse("2001:db8:1:2:ffff:ffff:ffff:fffe")));
    }

    [Fact]
    public void Neighbouring_IPv6_64s_count_apart()
    {
        ClientAddressKey.From(IPAddress.Parse("2001:db8:1:2::1"))
            .Should().NotBe(ClientAddressKey.From(IPAddress.Parse("2001:db8:1:3::1")));
    }

    [Fact]
    public void A_request_without_an_address_counts_in_one_shared_bucket()
    {
        ClientAddressKey.From(null).Should().Be(ClientAddressKey.From(null))
            .And.NotBe(ClientAddressKey.From(IPAddress.Loopback));
    }
}
