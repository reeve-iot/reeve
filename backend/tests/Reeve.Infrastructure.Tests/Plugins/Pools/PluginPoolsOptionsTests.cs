using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PluginPoolsOptionsTests
{
    [Fact]
    public void Without_any_default_pool_setting_the_start_is_valid()
    {
        Validator().Validate(null, new PluginPoolsOptions()).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("Launch", "Child")]
    [InlineData("Launch", "None")]
    [InlineData("Launch", "not-a-mode")]
    [InlineData("HostPath", "Reeve.PluginHost.dll")]
    [InlineData("StartTimeout", "00:00:00")]
    [InlineData("RestartDelay", "00:00:00.010")]
    [InlineData("RestartDelayMax", "01:00:00")]
    [InlineData("StableAfter", "00:00:00")]
    [InlineData("ShutdownTimeout", "00:10:00")]
    public void A_setting_only_the_launched_pool_read_is_ignored_like_any_unknown_key(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [$"Plugins:Pools:Default:{key}"] = value }).Build();
        var options = configuration.GetSection(PluginPoolsOptions.SectionName).Get<PluginPoolsOptions>()!;

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("Plugins:Pools:Default:Token")]
    [InlineData("Plugins:Pools:Default:RequiredProcesses")]
    public void A_leftover_default_pool_setting_refuses_the_start_and_says_what_to_do(string key)
    {
        var options = new PluginPoolsOptions();

        var result = Validator((key, "set")).Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:Token and Plugins:Pools:Default:RequiredProcesses are not read")
            .And.Contain("Settings > Plugins > Pools").And.Contain("Plugins__Pools__Default__Token_FILE");
    }

    [Theory]
    [InlineData("Managed:Pools:Pools:0:Id", "garage")]
    [InlineData("Managed:Pools:Pools:0:Token_FILE", "/run/secrets/garage")]
    [InlineData("Managed:Pools:Enabled", "true")]
    public void A_leftover_managed_pools_section_refuses_the_start_and_says_what_to_do(string key, string value)
    {
        var result = Validator((key, value)).Validate(null, new PluginPoolsOptions());

        result.Failed.Should().BeTrue();
        result.Failures.Should().ContainSingle().Which.Should().Be(PluginPoolsOptionsValidator.LeftoverManagedPoolsText);
    }

    [Fact]
    public void A_managed_section_of_another_feature_does_not_refuse_the_start()
    {
        Validator(("Managed:Indexes:Indexes:0:Key", "acme")).Validate(null, new PluginPoolsOptions()).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_leftover_default_pool_token_refuses_the_start()
    {
        var options = new PluginPoolsOptions();

        Validator(("Plugins:Pools:Default:Token", ConnectingToken)).Validate(null, options).Failed.Should().BeTrue();
    }

    [Fact]
    public void A_leftover_default_pool_token_is_never_echoed()
    {
        var options = new PluginPoolsOptions();

        var result = Validator(("Plugins:Pools:Default:Token", ConnectingToken)).Validate(null, options);

        result.FailureMessage.Should().NotContain(ConnectingToken);
    }

    private PluginPoolsOptions WithSection(string? listenAddress, int? port, string? advertisedHost)
    {
        return new PluginPoolsOptions
        {
            EgressProxy = new PoolEgressProxyOptions { ListenAddress = listenAddress, Port = port, AdvertisedHost = advertisedHost },
        };
    }

    [Fact]
    public void Without_the_egress_proxy_section_the_options_are_valid()
    {
        var options = new PluginPoolsOptions();

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_section_with_none_of_the_three_keys_is_the_same_as_no_section()
    {
        var options = WithSection(null, null, null);

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("0.0.0.0", 9000, "reeve.example.org")]
    [InlineData("10.1.2.3", 1, "10.1.2.3")]
    [InlineData("::", 65535, "backend")]
    public void A_complete_egress_proxy_section_is_valid_for_an_address_a_port_and_a_host_name(
        string listenAddress, int port, string advertisedHost)
    {
        var options = WithSection(listenAddress, port, advertisedHost);

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("0.0.0.0", null, null, "Port", "AdvertisedHost")]
    [InlineData(null, 9000, null, "ListenAddress", "AdvertisedHost")]
    [InlineData(null, null, "backend", "ListenAddress", "Port")]
    [InlineData("0.0.0.0", 9000, null, "AdvertisedHost", null)]
    [InlineData(null, 9000, "backend", "ListenAddress", null)]
    [InlineData("0.0.0.0", null, "backend", "Port", null)]
    public void A_partial_egress_proxy_section_is_refused_naming_the_missing_keys(
        string? listenAddress, int? port, string? advertisedHost, string missing, string? alsoMissing)
    {
        var options = WithSection(listenAddress, port, advertisedHost);

        var result = Validator().Validate(null, options);

        result.Failed.Should().BeTrue();
        var expectedMissing = alsoMissing is null ? new[] { missing } : new[] { missing, alsoMissing };
        foreach (var key in new[] { "ListenAddress", "Port", "AdvertisedHost" })
        {
            if (expectedMissing.Contains(key))
            {
                result.FailureMessage.Should().Contain($"Plugins:Pools:EgressProxy:{key}");
            }
            else
            {
                result.FailureMessage.Should().NotContain($"Plugins:Pools:EgressProxy:{key}");
            }
        }
    }

    [Theory]
    [InlineData("backend.example")]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1.2.3")]
    [InlineData("10.0.0.256")]
    [InlineData("010.0.0.1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("[::]:9000")]
    [InlineData("[::1]")]
    public void A_listen_address_that_is_not_an_address_is_refused_naming_its_key(string listenAddress)
    {
        var options = WithSection(listenAddress, 9000, "backend");

        var result = Validator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:EgressProxy:ListenAddress");
    }

    [Fact]
    public void An_invalid_listen_address_is_refused_with_the_ipv4_wildcard_as_the_only_example()
    {
        var options = WithSection("not-an-address", 9000, "backend");

        var result = Validator().Validate(null, options);

        result.FailureMessage.Should().Contain("such as 0.0.0.0.");
        result.FailureMessage.Should().NotContain("::");
    }

    [Theory]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("0:0:0:0:0:0:0:1")]
    [InlineData("2001:0db8:0000:0000:0000:0000:0000:0001")]
    public void An_ipv6_listen_address_is_valid(string listenAddress)
    {
        var options = WithSection(listenAddress, 9000, "backend");

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("::1")]
    public void Port_zero_is_valid_on_a_loopback_listen_address(string listenAddress)
    {
        var options = WithSection(listenAddress, 0, "127.0.0.1");

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("10.1.2.3")]
    public void Port_zero_is_refused_on_a_listen_address_that_is_not_loopback_naming_its_key(string listenAddress)
    {
        var options = WithSection(listenAddress, 0, "backend");

        var result = Validator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:EgressProxy:Port").And.Contain("loopback");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void A_port_outside_its_range_is_refused_naming_its_key(int port)
    {
        var options = WithSection("0.0.0.0", port, "backend");

        var result = Validator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:EgressProxy:Port");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("http://backend")]
    [InlineData("backend:9000")]
    public void An_advertised_host_that_is_no_host_name_is_refused_naming_its_key(string advertisedHost)
    {
        var options = WithSection("0.0.0.0", 9000, advertisedHost);

        var result = Validator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:EgressProxy:AdvertisedHost");
    }

    [Theory]
    [InlineData(253, true)]
    [InlineData(254, false)]
    public void An_advertised_host_is_valid_up_to_253_characters(int length, bool valid)
    {
        var host = HostOfLength(length);
        host.Length.Should().Be(length);
        var options = WithSection("0.0.0.0", 9000, host);

        var result = Validator().Validate(null, options);

        result.Succeeded.Should().Be(valid);
        if (!valid)
        {
            result.FailureMessage.Should().Contain("Plugins:Pools:EgressProxy:AdvertisedHost");
        }
    }

    private static string HostOfLength(int length)
    {
        var labels = new List<string>();
        var remaining = length;
        while (remaining > 61)
        {
            labels.Add(new string('a', 60));
            remaining -= 61;
        }

        labels.Add(new string('a', remaining));
        return string.Join('.', labels);
    }

    [Theory]
    [InlineData("backend")]
    [InlineData("back_end")]
    [InlineData("backend.example.org.")]
    [InlineData("192.168.1.10")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("fd00::10")]
    public void An_advertised_host_the_framework_accepts_is_valid(string advertisedHost)
    {
        var options = WithSection("0.0.0.0", 9000, advertisedHost);

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    private static string ConnectingToken => PoolTokens.Prefix + new string('a', 43);

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public void A_heartbeat_out_of_range_is_refused(int seconds)
    {
        var options = new PluginPoolsOptions { HeartbeatSeconds = seconds };

        var result = Validator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:HeartbeatSeconds must be between 1 and 30 seconds.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    public void A_heartbeat_of_one_to_thirty_seconds_passes(int seconds)
    {
        var options = new PluginPoolsOptions { HeartbeatSeconds = seconds };

        Validator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(5, 30)]
    [InlineData(10, 45)]
    [InlineData(30, 105)]
    public void The_session_grace_is_three_heartbeats_and_the_bound_on_the_exit_of_the_pool(int seconds, int graceSeconds)
    {
        new PluginPoolsOptions { HeartbeatSeconds = seconds }.SessionGrace().Should().Be(TimeSpan.FromSeconds(graceSeconds));
    }

    private static PluginPoolsOptionsValidator Validator(params (string Key, string Value)[] settings) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, (string?)setting.Value))).Build());
}
