using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Versioning;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class VirtualDevicesReleasePickTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HostSdkVersion = "1.4.0";
    private static readonly Guid RepositoryId = Guid.NewGuid();

    private sealed class FakeAppVersion(SemVer version) : IAppVersionProvider
    {
        public string InformationalVersion => version.ToString();
        public SemVer Version => version;
    }

    private static PluginRepositoryRelease Release(string version, string floor) => new(
        Guid.NewGuid(), RepositoryId, version, DateTimeOffset.UnixEpoch,
        $$"""{"pluginTypeId":"virtual-devices","version":"{{version}}","dllAssetName":"V.dll","builds":[{"targetFramework":"net10.0","sha256":"{{Hash}}","minSdkVersion":"{{floor}}"}]}""",
        $"oci://x:{version}", Hash, isYanked: false, DateTimeOffset.UnixEpoch);

    private static Func<PluginRepositoryRelease, string?> Host(CompatibilityEnforcementMode mode)
    {
        SemVer.TryParse("8.4.1", out var version);
        var enforcer = new CompatibilityEnforcer(
            new FakeAppVersion(version), Options.Create(new CompatibilityOptions { CompatibilityEnforcement = mode }));
        SemVer.TryParse(HostSdkVersion, out var sdk);
        var host = new HostRuntimeVersion(10, version, WarnOnFloor: mode == CompatibilityEnforcementMode.Warn) { SdkVersion = sdk };
        return release => VirtualDevicesRelease.HostRefusal(release, host, enforcer);
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void The_demo_seed_installs_the_newest_release_this_host_can_load(CompatibilityEnforcementMode mode)
    {
        var pick = VirtualDevicesRelease.PickLatestLoadable(
            [Release("2.6.0", "1.3.0"), Release("2.7.0", "1.5.0")], Host(mode));

        pick.Should().Be(new VirtualDevicesRelease.LatestLoadable(RepositoryId, "2.6.0", null));
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void With_no_loadable_release_the_demo_seed_names_the_host_as_the_reason(CompatibilityEnforcementMode mode)
    {
        var pick = VirtualDevicesRelease.PickLatestLoadable([Release("2.7.0", "1.5.0")], Host(mode));

        pick.Version.Should().BeNull();
        pick.RepositoryId.Should().Be(RepositoryId);
        pick.HostRefusal.Should().Contain("1.5.0").And.Contain($"SDK {HostSdkVersion}");
    }

    [Fact]
    public void The_demo_seed_takes_the_newest_stable_release_over_a_pre_release_of_a_higher_core()
    {
        var pick = VirtualDevicesRelease.PickLatestLoadable(
            [Release("2.6.0", "1.3.0"), Release("2.7.0-rc.1", "1.3.0")], Host(CompatibilityEnforcementMode.Enforce));

        pick.Version.Should().Be("2.6.0");
    }
}
