using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BackendClusterOptionsTests
{
    private readonly BackendClusterOptionsValidator validator = new();

    [Fact]
    public void The_defaults_are_valid_and_name_the_silo_port_and_no_address()
    {
        var options = new BackendClusterOptions();

        validator.Validate(null, options).Should().Be(ValidateOptionsResult.Success);
        options.SiloPort.Should().Be(BackendClusterOptions.DefaultSiloPort);
        options.ParsedAdvertisedAddress().Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void A_silo_port_outside_the_tcp_range_is_refused_naming_the_setting(int port)
    {
        var result = validator.Validate(null, new BackendClusterOptions { SiloPort = port });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(BackendClusterOptions.SiloPortSetting);
    }

    [Theory]
    [InlineData("10.4.0.7")]
    [InlineData("2001:db8::1")]
    public void An_ip_address_written_in_full_is_accepted_and_parsed(string address)
    {
        var options = new BackendClusterOptions { AdvertisedAddress = address };

        validator.Validate(null, options).Should().Be(ValidateOptionsResult.Success);
        options.ParsedAdvertisedAddress().Should().Be(IPAddress.Parse(address));
    }

    [Theory]
    [InlineData("backend-0.reeve.svc")]
    [InlineData("10.4.7")]
    [InlineData("010.004.000.007")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("10.4.0.7:11111")]
    public void A_host_name_an_abbreviated_address_or_a_wildcard_is_refused_naming_the_setting(string address)
    {
        var result = validator.Validate(null, new BackendClusterOptions { AdvertisedAddress = address });

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(BackendClusterOptions.AdvertisedAddressSetting);
    }

    [Fact]
    public void A_blank_address_counts_as_unset()
    {
        var options = new BackendClusterOptions { AdvertisedAddress = "  " };

        validator.Validate(null, options).Should().Be(ValidateOptionsResult.Success);
        options.ParsedAdvertisedAddress().Should().BeNull();
    }
}
