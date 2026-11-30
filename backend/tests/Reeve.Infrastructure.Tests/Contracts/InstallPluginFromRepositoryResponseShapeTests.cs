using AwesomeAssertions;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Infrastructure.Tests.Contracts;

public sealed class InstallPluginFromRepositoryResponseShapeTests
{
    [Fact]
    public void Construction_without_RequiresRestart_defaults_to_false()
    {
        var response = new InstallPluginFromRepositoryResponse(
            "acme.endpoint", "1.0.0", "/plugins/x/plugin.wasm");

        response.RequiresRestart.Should().BeFalse(
            "an install that hot-registered must not falsely tell the operator to restart");
    }

    [Fact]
    public void HostUpgradeReason_is_absent_by_default_and_never_implies_a_restart()
    {
        var clean = new InstallPluginFromRepositoryResponse(
            "acme.endpoint", "1.0.0", "/plugins/x/plugin.wasm");
        clean.HostUpgradeReason.Should().BeNull();

        var blocked = new InstallPluginFromRepositoryResponse(
            "acme.endpoint", "1.0.0", "/plugins/x/plugin.dll",
            HostUpgradeReason: "Manifest requires backend >= 2.39.0; running host is 2.37.1.");

        blocked.HostUpgradeReason.Should().Contain("2.39.0").And.Contain("2.37.1");
        blocked.RequiresRestart.Should().BeFalse();
    }
}
