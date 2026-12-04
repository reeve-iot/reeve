using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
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
        { "HeartbeatSeconds", options => options.HeartbeatSeconds = 0 },
        { "HeartbeatSeconds", options => options.HeartbeatSeconds = 31 },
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
    public void Types_is_empty_by_default()
    {
        new DefaultPoolOptions().Types.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_type_entry_fails_validation(string entry)
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile, Types = ["pool-fixture", entry] } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Failed.Should().BeTrue();
        result.FailureMessage.Should().Contain("Plugins:Pools:Default:Types");
    }

    [Fact]
    public void Named_types_pass_validation()
    {
        File.WriteAllBytes(hostFile, []);
        var options = new PluginPoolsOptions { Default = { HostPath = hostFile, Types = ["pool-fixture", "other"] } };

        var result = new PluginPoolsOptionsValidator().Validate(null, options);

        result.Succeeded.Should().BeTrue();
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

    public void Dispose()
    {
        File.Delete(hostFile);
    }
}
