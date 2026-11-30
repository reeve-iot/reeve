using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session.Client;
using Xunit;

namespace Reeve.Adapters.Protocol.Tests.Session.Client;

public sealed class WorkloadSessionEnvironmentTests
{
    private static Func<string, string?> Lookup(IDictionary<string, string?> map) => name =>
        map.TryGetValue(name, out var value) ? value : null;

    private static Dictionary<string, string?> RequiredEnv() => new()
    {
        [WorkloadSessionOptions.EnvVars.GatewayUrl] = "wss://gw.example/ws/workloads/abc",
        [WorkloadSessionOptions.EnvVars.WorkloadToken] = "rwt_token",
        [WorkloadSessionOptions.EnvVars.SpecHash] = "sha256:abc",
        [WorkloadSessionOptions.EnvVars.InstanceId] = "11111111-1111-1111-1111-111111111111",
        [WorkloadSessionOptions.EnvVars.AppVersion] = "1.2.3",
    };

    [Fact]
    public void Maps_all_required_gateway_variables()
    {
        var options = WorkloadSessionEnvironment.FromLookup(Lookup(RequiredEnv()));

        options.GatewayUrl.Should().Be(new Uri("wss://gw.example/ws/workloads/abc"));
        options.WorkloadToken.Should().Be("rwt_token");
        options.SpecHash.Should().Be("sha256:abc");
        options.InstanceId.Should().Be("11111111-1111-1111-1111-111111111111");
        options.AppVersion.Should().Be("1.2.3");
    }

    [Fact]
    public void Maps_backend_base_url_from_REEVE_BACKEND_URL()
    {
        var env = RequiredEnv();
        env[WorkloadSessionOptions.EnvVars.BackendBaseUrl] = "https://reeve.example.com";

        var options = WorkloadSessionEnvironment.FromLookup(Lookup(env));

        options.BackendBaseUrl.Should().Be("https://reeve.example.com");
    }

    [Fact]
    public void Backend_base_url_env_name_is_REEVE_BACKEND_URL()
    {
        WorkloadSessionOptions.EnvVars.BackendBaseUrl.Should().Be("REEVE_BACKEND_URL");
    }

    [Fact]
    public void Backend_base_url_is_optional_null_when_absent()
    {
        var options = WorkloadSessionEnvironment.FromLookup(Lookup(RequiredEnv()));

        options.BackendBaseUrl.Should().BeNull();
    }

    [Fact]
    public void Backend_base_url_blank_is_normalized_to_null()
    {
        var env = RequiredEnv();
        env[WorkloadSessionOptions.EnvVars.BackendBaseUrl] = "   ";

        var options = WorkloadSessionEnvironment.FromLookup(Lookup(env));

        options.BackendBaseUrl.Should().BeNull();
    }

    [Fact]
    public void Missing_gateway_url_fails_fast_but_missing_backend_url_does_not()
    {
        var env = RequiredEnv();
        env.Remove(WorkloadSessionOptions.EnvVars.GatewayUrl);

        var act = () => WorkloadSessionEnvironment.FromLookup(Lookup(env));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{WorkloadSessionOptions.EnvVars.GatewayUrl}*");
    }
}
