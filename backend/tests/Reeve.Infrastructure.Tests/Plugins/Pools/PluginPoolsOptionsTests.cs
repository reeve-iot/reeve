using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.PluginHost.Instances;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PluginPoolsOptionsTests : IDisposable
{
    private readonly string hostFile = Path.Combine(Path.GetTempPath(), $"reeve-pool-host-{Guid.NewGuid():N}.dll");

    public static TheoryData<string, Action<DefaultPoolOptions>> OutOfRange => new()
    {
        { "StartTimeout", options => options.StartTimeout = TimeSpan.Zero },
        { "StartTimeout", options => options.StartTimeout = TimeSpan.FromMinutes(6) },
        { "RestartDelay", options => options.RestartDelay = options.RestartDelayMax + TimeSpan.FromSeconds(1) },
        { "RestartDelay", options => options.RestartDelay = TimeSpan.FromMilliseconds(99) },
        { "RestartDelayMax", options => options.RestartDelayMax = TimeSpan.FromMinutes(6) },
        { "StableAfter", options => options.StableAfter = options.RestartDelayMax - TimeSpan.FromSeconds(1) },
        { "ShutdownTimeout", options => options.ShutdownTimeout = TimeSpan.FromMinutes(2) },
        { "ShutdownTimeout", options => options.ShutdownTimeout = TimeSpan.FromMilliseconds(500) },
    };

    [Fact]
    public void Validation_fails_when_the_host_file_does_not_exist()
    {
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain(hostFile).And.Contain("Plugins:Pools:Default:HostPath");
    }

    [Fact]
    public void Validation_passes_for_the_defaults_when_the_host_file_exists()
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public void The_default_shutdown_timeout_covers_the_pools_session_end()
    {
        var sessionEnd = PoolInstanceHost.ShutdownBudget + new PoolSessionOptions().DisposeDrainTimeout;

        new PluginPoolsOptions().Default.ShutdownTimeout.Should().BeGreaterThan(sessionEnd);
    }

    [Fact]
    public void A_relative_host_path_resolves_to_a_full_path()
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, hostFile);
        var options = new DefaultPoolOptions { HostPath = relative };

        var resolved = options.ResolveHostPath();

        Path.IsPathFullyQualified(resolved).Should().BeTrue();
        resolved.Should().Be(hostFile);
    }

    [Theory]
    [MemberData(nameof(OutOfRange))]
    public void A_value_out_of_range_fails_and_names_its_key(string key, Action<DefaultPoolOptions> change)
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile } };
        change(options.Default);

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain($"Plugins:Pools:Default:{key}");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public void A_required_process_count_beyond_none_or_one_fails_for_a_launched_and_a_connecting_default(int count)
    {
        File.WriteAllBytes(hostFile, []);
        var launched = new PluginPoolsOptions { Default = { HostPath = hostFile, RequiredProcesses = count } };
        var connecting = new PluginPoolsOptions
        {
            Default = { Launch = DefaultPoolLaunch.None, Token = PoolTokens.Prefix + new string('a', 43), RequiredProcesses = count },
        };

        foreach (var options in new[] { launched, connecting })
        {
            var result = new PluginPoolsOptionsValidator().Validate(null, options);

            result.Failed.Should().BeTrue();
            result.FailureMessage.Should().Contain("Plugins:Pools:Default:RequiredProcesses");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void A_required_process_count_of_none_or_one_is_valid(int count)
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile, RequiredProcesses = count } };

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void An_empty_host_path_fails_and_names_its_key(string hostPath)
    {
        var options = new PluginPoolsOptions { Default = { HostPath = hostPath } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:HostPath");
    }

    [Fact]
    public void The_host_path_defaults_to_the_file_beside_the_backend()
    {
        new DefaultPoolOptions().ResolveHostPath().Should().Be(Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"));
    }

    [Fact]
    public void A_configured_host_path_is_used_as_given()
    {
        new DefaultPoolOptions { HostPath = hostFile }.ResolveHostPath().Should().Be(hostFile);
    }

    private PluginPoolsOptions WithSection(string? listenAddress, int? port, string? advertisedHost)
    {
        File.WriteAllBytes(hostFile, []);
        return new PluginPoolsOptions
        {
            Default = { HostPath = hostFile },
            EgressProxy = new PoolEgressProxyOptions { ListenAddress = listenAddress, Port = port, AdvertisedHost = advertisedHost },
        };
    }

    [Fact]
    public void Without_the_egress_proxy_section_the_options_are_valid()
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile } };

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void A_section_with_none_of_the_three_keys_is_the_same_as_no_section()
    {
        var options = WithSection(null, null, null);

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("0.0.0.0", 9000, "reeve.example.org")]
    [InlineData("10.1.2.3", 1, "10.1.2.3")]
    [InlineData("::", 65535, "backend")]
    public void A_complete_egress_proxy_section_is_valid_for_an_address_a_port_and_a_host_name(
        string listenAddress, int port, string advertisedHost)
    {
        var options = WithSection(listenAddress, port, advertisedHost);

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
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

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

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

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:EgressProxy:ListenAddress");
    }

    [Fact]
    public void An_invalid_listen_address_is_refused_with_the_ipv4_wildcard_as_the_only_example()
    {
        var options = WithSection("not-an-address", 9000, "backend");

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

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

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65536)]
    [InlineData(-1)]
    public void A_port_outside_its_range_is_refused_naming_its_key(int port)
    {
        var options = WithSection("0.0.0.0", port, "backend");

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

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

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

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

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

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

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    private static string ConnectingToken => PoolTokens.Prefix + new string('a', 43);

    [Theory]
    [InlineData(DefaultPoolLaunch.Child, 0)]
    [InlineData(DefaultPoolLaunch.Child, 31)]
    [InlineData(DefaultPoolLaunch.None, 0)]
    [InlineData(DefaultPoolLaunch.None, 31)]
    public void A_heartbeat_out_of_range_is_refused_whatever_the_default_pool_launch_is(DefaultPoolLaunch launch, int seconds)
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { HeartbeatSeconds = seconds, Default = { Launch = launch, HostPath = hostFile, Token = launch == DefaultPoolLaunch.None ? ConnectingToken : null } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:HeartbeatSeconds must be between 1 and 30 seconds.");
    }

    [Theory]
    [InlineData(DefaultPoolLaunch.Child, 1)]
    [InlineData(DefaultPoolLaunch.Child, 30)]
    [InlineData(DefaultPoolLaunch.None, 1)]
    [InlineData(DefaultPoolLaunch.None, 30)]
    public void A_heartbeat_of_one_to_thirty_seconds_passes_whatever_the_default_pool_launch_is(DefaultPoolLaunch launch, int seconds)
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { HeartbeatSeconds = seconds, Default = { Launch = launch, HostPath = hostFile, Token = launch == DefaultPoolLaunch.None ? ConnectingToken : null } };

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(5, 30)]
    [InlineData(10, 45)]
    [InlineData(30, 105)]
    public void The_session_grace_is_three_heartbeats_and_the_bound_on_the_exit_of_the_pool(int seconds, int graceSeconds)
    {
        new PluginPoolsOptions { HeartbeatSeconds = seconds }.SessionGrace().Should().Be(TimeSpan.FromSeconds(graceSeconds));
    }

    [Fact]
    public void A_launch_value_that_names_no_mode_is_refused_naming_its_key()
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile, Launch = (DefaultPoolLaunch)7 } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:Launch").And.Contain("Child").And.Contain("None");
    }

    [Fact]
    public void With_no_launch_a_missing_host_file_is_not_a_failure_and_the_token_is_enough()
    {
        var options = new PluginPoolsOptions { Default = { Launch = DefaultPoolLaunch.None, HostPath = hostFile, Token = ConnectingToken } };

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void With_no_launch_the_keys_of_a_launched_pool_are_not_validated()
    {
        var options = new PluginPoolsOptions { Default = { Launch = DefaultPoolLaunch.None, Token = ConnectingToken, StartTimeout = TimeSpan.Zero } };

        new PluginPoolsOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void With_no_launch_a_missing_token_is_refused_naming_its_key_and_what_to_set()
    {
        var options = new PluginPoolsOptions { Default = { Launch = DefaultPoolLaunch.None } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:Token").And.Contain("Plugins:Pools:Default:Launch");
    }

    [Theory]
    [InlineData("rpt_short")]
    [InlineData("not-a-pool-token-at-all")]
    public void With_no_launch_a_token_of_the_wrong_shape_is_refused_without_echoing_it(string token)
    {
        var options = new PluginPoolsOptions { Default = { Launch = DefaultPoolLaunch.None, Token = token } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:Token").And.Contain("rpt_").And.NotContain(token);
    }

    [Fact]
    public void With_a_launch_a_token_is_refused_naming_its_key_and_never_echoed()
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile, Token = ConnectingToken } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:Token").And.Contain("Plugins:Pools:Default:Launch").And.NotContain(ConnectingToken);
    }

    public void Dispose()
    {
        File.Delete(hostFile);
    }
}
