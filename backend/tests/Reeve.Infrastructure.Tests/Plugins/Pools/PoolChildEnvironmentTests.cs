using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolChildEnvironmentTests
{
    [Fact]
    public void Runtime_and_locale_variables_are_kept()
    {
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = "/usr/bin",
            ["DOTNET_ROOT"] = "/usr/share/dotnet",
            ["DOTNET_gcServer"] = "1",
            ["TZ"] = "Europe/Berlin",
            ["path"] = "/opt/bin",
        };

        var selected = PoolChildEnvironment.Select(environment);

        selected.Should().BeEquivalentTo(environment);
    }

    [Theory]
    [InlineData("ConnectionStrings__PrimaryDatabase")]
    [InlineData("Redis__ConnectionString")]
    [InlineData("REPLICA_ID")]
    [InlineData("ASPNETCORE_URLS")]
    [InlineData("Jwt__SigningKey")]
    public void A_backend_setting_is_dropped(string name)
    {
        var environment = new Dictionary<string, string> { ["PATH"] = "/usr/bin", [name] = "secret" };

        var selected = PoolChildEnvironment.Select(environment);

        selected.Keys.Should().BeEquivalentTo(["PATH"]);
    }
}
