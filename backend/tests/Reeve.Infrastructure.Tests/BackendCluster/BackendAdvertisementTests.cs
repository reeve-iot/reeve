using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendAdvertisementTests
{
    [Fact]
    public void Without_a_configured_address_the_lowest_ipv4_address_that_is_neither_loopback_nor_link_local_is_advertised()
    {
        IPAddress[] addresses = [IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("fe80::1"), IPAddress.Parse("169.254.3.4"), IPAddress.Parse("10.4.0.7"), IPAddress.Parse("172.18.0.2")];

        var choice = BackendAdvertisement.Choose(null, addresses);

        choice.Should().Be(new BackendAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7")));
    }

    [Theory]
    [InlineData("172.18.0.5", "172.19.0.2")]
    [InlineData("172.19.0.2", "172.18.0.5")]
    [InlineData("172.18.0.5", "172.18.0.40")]
    [InlineData("172.18.0.40", "172.18.0.5")]
    public void The_order_of_the_interfaces_does_not_change_the_advertised_address(string first, string second)
    {
        var choice = BackendAdvertisement.Choose(null, [IPAddress.Parse(first), IPAddress.Parse(second)]);

        choice.Should().Be(new BackendAdvertisementChoice.Advertised(IPAddress.Parse("172.18.0.5")));
    }

    [Fact]
    public void A_configured_address_is_advertised_in_place_of_every_host_address()
    {
        var choice = BackendAdvertisement.Choose(IPAddress.Parse("203.0.113.9"), [IPAddress.Parse("10.4.0.7")]);

        choice.Should().Be(new BackendAdvertisementChoice.Advertised(IPAddress.Parse("203.0.113.9")));
    }

    [Fact]
    public void A_host_with_no_usable_address_and_no_configured_one_refuses_naming_the_setting_the_operator_can_set()
    {
        var choice = BackendAdvertisement.Choose(null, [IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("169.254.3.4"), IPAddress.Parse("2001:db8::1")]);

        choice.Should().BeOfType<BackendAdvertisementChoice.NoAddress>();
        BackendAdvertisementChoice.NoAddress.Text.Should().Contain(BackendClusterOptions.AdvertisedAddressSetting);
    }
}
