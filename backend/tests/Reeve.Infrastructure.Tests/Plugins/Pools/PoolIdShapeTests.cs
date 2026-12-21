using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost;
using Reeve.PluginHost.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolIdShapeTests
{
    public static TheoryData<string, bool> Ids => new()
    {
        { string.Empty, false },
        { "a", true },
        { "garage", true },
        { "a-b-1", true },
        { new string('a', 63), true },
        { new string('a', 64), false },
        { "Garage", false },
        { "under_score", false },
        { "garage\n", false },
        { "default", true },
        { "-", false },
        { "a-", false },
        { "-a", false },
        { "-a-", false },
        { "a-b-", false },
        { "0", true },
        { "0-a-0", true },
        { "a--b", true },
        { "a" + new string('-', 61) + "b", true },
        { "a" + new string('-', 62), false },
    };

    [Theory]
    [MemberData(nameof(Ids))]
    public void The_pool_host_and_the_domain_agree_on_the_shape_of_a_pool_id(string id, bool valid)
    {
        PoolConnectSettings.IsPoolId(id).Should().Be(valid);
        PluginPool.HasShape(id).Should().Be(valid);
    }

    [Fact]
    public void The_connect_settings_read_default_as_an_ordinary_pool_id()
    {
        var variables = new Dictionary<string, string>
        {
            [PoolConnectSettings.PoolIdVariable] = PoolIds.Default,
            [PoolConnectSettings.UrlVariable] = "ws://backend.example:8080",
            [PoolConnectSettings.TokenVariable] = "a-token",
            [PoolConnectSettings.FilesDirectoryVariable] = Path.GetFullPath(Path.GetTempPath()),
            [PoolSiloEndpointSettings.SiloPortVariable] = "11111",
            [PoolSiloEndpointSettings.GatewayPortVariable] = "30000",
            [PoolHealthSettings.PortVariable] = "8080",
        };

        var read = PoolConnectSettings.TryRead(name => variables.GetValueOrDefault(name), _ => null, out var settings, out var error);

        read.Should().BeTrue();
        error.Should().BeNull();
        settings!.PoolId.Should().Be(PoolIds.Default);
    }
}
