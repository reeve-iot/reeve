using AwesomeAssertions;
using Reeve.PluginHost.Cluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolSiloEndpointSettingsTests
{
    [Theory]
    [InlineData(PoolSiloEndpointSettings.SiloPortVariable)]
    [InlineData(PoolSiloEndpointSettings.GatewayPortVariable)]
    public void A_missing_port_is_refused_by_the_name_of_its_variable_and_what_it_is_for(string missing)
    {
        var variables = Complete();
        variables.Remove(missing);

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(missing).And.Contain("must be set").And.Contain("expose");
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("-1")]
    [InlineData("eleven")]
    [InlineData("11111 ")]
    public void A_port_that_is_not_a_tcp_port_is_refused_by_the_name_of_its_variable(string value)
    {
        var variables = Complete();
        variables[PoolSiloEndpointSettings.SiloPortVariable] = value;

        var read = Read(variables);

        read.Settings.Should().BeNull();
        read.Error.Should().Contain(PoolSiloEndpointSettings.SiloPortVariable);
    }

    [Fact]
    public void The_two_listen_ports_must_differ()
    {
        var variables = Complete();
        variables[PoolSiloEndpointSettings.GatewayPortVariable] = "11111";

        Read(variables).Error.Should().Contain(PoolSiloEndpointSettings.SiloPortVariable).And.Contain(PoolSiloEndpointSettings.GatewayPortVariable);
    }

    [Fact]
    public void An_advertised_address_that_is_not_an_ip_address_is_refused()
    {
        var variables = Complete();
        variables[PoolSiloEndpointSettings.AdvertisedAddressVariable] = "pool.example";

        Read(variables).Error.Should().Contain(PoolSiloEndpointSettings.AdvertisedAddressVariable).And.Contain("IP address");
    }

    [Theory]
    [InlineData("1")]
    [InlineData("10.1")]
    [InlineData("010.004.000.007")]
    [InlineData("0.0.0.0")]
    public void An_advertised_address_that_is_not_written_in_full_or_is_a_wildcard_is_refused(string value)
    {
        var variables = Complete();
        variables[PoolSiloEndpointSettings.AdvertisedAddressVariable] = value;

        Read(variables).Error.Should().Contain(PoolSiloEndpointSettings.AdvertisedAddressVariable);
    }

    [Fact]
    public void Advertised_ports_without_an_advertised_address_are_refused_because_they_would_change_nothing()
    {
        var variables = Complete();
        variables[PoolSiloEndpointSettings.AdvertisedSiloPortVariable] = "41111";

        Read(variables).Error.Should().Contain(PoolSiloEndpointSettings.AdvertisedSiloPortVariable).And.Contain(PoolSiloEndpointSettings.AdvertisedAddressVariable);
    }

    [Fact]
    public void A_complete_environment_with_an_override_is_read()
    {
        var variables = Complete();
        variables[PoolSiloEndpointSettings.AdvertisedAddressVariable] = "203.0.113.9";
        variables[PoolSiloEndpointSettings.AdvertisedGatewayPortVariable] = "40000";

        var read = Read(variables);

        read.Error.Should().BeNull();
        read.Settings.Should().Be(new PoolSiloEndpointSettings(11111, 30000, System.Net.IPAddress.Parse("203.0.113.9"), null, 40000));
    }

    [Fact]
    public void The_connect_settings_refuse_a_start_without_the_silo_ports()
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = "garage",
            [PoolConnectSettings.UrlVariable] = "ws://backend.example:8080",
            [PoolConnectSettings.TokenVariable] = "token-value",
            [PoolConnectSettings.FilesDirectoryVariable] = Path.GetFullPath("pool-files"),
        };

        var read = PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error);

        read.Should().BeFalse();
        settings.Should().BeNull();
        error.Should().Contain(PoolSiloEndpointSettings.SiloPortVariable).And.NotContain("token-value");
    }

    private static Dictionary<string, string> Complete() => new()
    {
        [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
        [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
    };

    private static (PoolSiloEndpointSettings? Settings, string? Error) Read(Dictionary<string, string> variables)
    {
        var read = PoolSiloEndpointSettings.TryRead(name => variables.GetValueOrDefault(name), out var settings, out var error);
        read.Should().Be(settings is not null);
        return (settings, error);
    }
}
