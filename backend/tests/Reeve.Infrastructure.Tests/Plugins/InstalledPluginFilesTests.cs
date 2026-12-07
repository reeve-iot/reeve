using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginFilesTests
{
    [Fact]
    public void CompareInstalledVersions_RanksPrereleaseBelowReleaseCore()
    {
        InstalledPluginFiles.CompareInstalledVersions("1.0.0-rc1", "1.0.0").Should().BeLessThan(0,
            "a prerelease must rank below its release core (SemVer precedence)");
        InstalledPluginFiles.CompareInstalledVersions("1.0.0", "1.0.0-rc1").Should().BeGreaterThan(0,
            "the release core must rank above its prerelease");
    }

    [Fact]
    public void CompareInstalledVersions_IgnoresBuildMetadata()
    {
        InstalledPluginFiles.CompareInstalledVersions("1.0.0+build.1", "1.0.0").Should().Be(0,
            "build metadata must not affect version precedence");
    }

    [Fact]
    public void CompareInstalledVersions_HigherCorePrereleaseStillWinsOverLowerStable()
    {
        InstalledPluginFiles.CompareInstalledVersions("1.0.1-rc1", "1.0.0").Should().BeGreaterThan(0);
    }
}
