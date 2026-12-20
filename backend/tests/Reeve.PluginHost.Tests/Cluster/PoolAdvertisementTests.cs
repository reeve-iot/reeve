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
        var choice = PoolAdvertisement.Choose(Listening, [IPAddress.Loopback, IPAddress.IPv6Loopback, IPAddress.Parse("169.254.3.4")]);

        choice.Should().BeOfType<PoolAdvertisementChoice.NoAddress>();
        PoolAdvertisementChoice.NoAddress.Text.Should().Contain(PoolSiloEndpointSettings.AdvertisedAddressVariable);
    }

    [Fact]
    public void A_link_local_address_is_never_chosen_while_a_routable_one_follows_it()
    {
        var choice = PoolAdvertisement.Choose(Listening, [IPAddress.Parse("169.254.3.4"), IPAddress.Parse("10.4.0.7")]);

        choice.Should().Be(new PoolAdvertisementChoice.Advertised(IPAddress.Parse("10.4.0.7"), 11111, 30000));
    }

    [Fact]
    public void A_pool_with_no_usable_address_is_refused_once_at_start_with_the_text_the_operator_needs()
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = "ws://backend.example:8080",
            [PoolConnectSettings.TokenVariable] = "token-value",
            [PoolConnectSettings.FilesDirectoryVariable] = Path.GetFullPath("pool-files"),
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            [PoolHealthSettings.PortVariable] = "8080",
        };
        PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out _).Should().BeTrue();
        using var bound = new PoolExitBound(TimeProvider.System, _ => { }, TextWriter.Null);

        var created = PoolProcess.TryCreate(settings!, [IPAddress.Loopback], TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, bound, null, null, out var process, out var error);

        created.Should().BeFalse();
        process.Should().BeNull();
        error.Should().Contain(PoolSiloEndpointSettings.AdvertisedAddressVariable).And.NotContain("token-value");
    }
}
