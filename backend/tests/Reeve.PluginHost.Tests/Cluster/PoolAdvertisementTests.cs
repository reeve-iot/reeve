using System.Net;
using AwesomeAssertions;
using Reeve.PluginHost.Cluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolAdvertisementTests
{
    private static readonly PoolSiloEndpointSettings Listening = new(11111, 30000, null, null, null);

    [Fact]
    public void Without_an_override_the_pool_advertises_the_first_non_loopback_ipv4_address_with_its_listen_ports()
    {
        IPAddress[] addresses = [IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("fe80::1"), IPAddress.Parse("10.4.0.7"), IPAddress.Parse("172.18.0.2")];

        var choice = PoolAdvertisement.Choose(Listening, addresses);

        choice.Should().Be(new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));
    }

    [Fact]
    public void An_override_is_advertised_in_place_of_the_container_address_and_keeps_the_listen_ports()
    {
        var settings = Listening with { AdvertisedAddress = IPAddress.Parse("203.0.113.9") };

        var choice = PoolAdvertisement.Choose(settings, [IPAddress.Parse("10.4.0.7")]);

        choice.Should().Be(new PoolAdvertisementChoice.Advertised(IPAddress.Parse("203.0.113.9"), 11111, 30000));
    }

    [Fact]
    public void An_override_with_ports_advertises_those_ports_and_each_defaults_to_its_listen_port()
    {
        var both = Listening with { AdvertisedAddress = IPAddress.Parse("203.0.113.9"), AdvertisedSiloPort = 41111, AdvertisedGatewayPort = 40000 };
        var siloOnly = Listening with { AdvertisedAddress = IPAddress.Parse("203.0.113.9"), AdvertisedSiloPort = 41111 };

        PoolAdvertisement.Choose(both, []).Should().Be(new PoolAdvertisementChoice.Advertised(IPAddress.Parse("203.0.113.9"), 41111, 40000));
        PoolAdvertisement.Choose(siloOnly, []).Should().Be(new PoolAdvertisementChoice.Advertised(IPAddress.Parse("203.0.113.9"), 41111, 30000));
    }

    [Fact]
    public void A_host_with_no_usable_address_and_no_override_refuses_with_the_variable_the_operator_can_set()
    {
        var choice = PoolAdvertisement.Choose(Listening, [IPAddress.Loopback, IPAddress.IPv6Loopback]);

        choice.Should().BeOfType<PoolAdvertisementChoice.NoAddress>();
        var refused = () => choice.Require();
        refused.Should().Throw<PoolSiloRefusedException>().WithMessage($"*{PoolSiloEndpointSettings.AdvertisedAddressVariable}*");
    }
}
