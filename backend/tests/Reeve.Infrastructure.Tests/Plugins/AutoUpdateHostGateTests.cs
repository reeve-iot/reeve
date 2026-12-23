using AwesomeAssertions;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class AutoUpdateHostGateTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HostVersion = "8.4.1";
    private const string HostSdkVersion = "1.4.0";
    private const string Baseline = "7.16.0";

    private static IHostRuntimeVersion Host(CompatibilityEnforcementMode mode, int runtime = 10, string sdkVersion = HostSdkVersion)
    {
        var version = SemVer.TryParse(HostVersion, out var parsedVersion) ? parsedVersion : default;
        var sdk = SemVer.TryParse(sdkVersion, out var parsedSdk) ? parsedSdk : default;
        return new HostRuntimeVersion(runtime, version, WarnOnFloor: mode == CompatibilityEnforcementMode.Warn) { SdkVersion = sdk };
    }

    private static string Build(int framework, string floor) =>
        $$"""{"targetFramework":"net{{framework}}.0","sha256":"{{Hash}}","minSdkVersion":"{{floor}}"}""";

    private static string DeclaredMember(bool declared) =>
        declared ? $",\"declared\":{DeclaredManifests.Section(PluginFixtureEntry.FilePath, "duplicate-id").ToJsonString()}" : "";

    private static string DualBuild(string version, string floor, bool declared = true) =>
        $$"""{"pluginTypeId":"matter","displayName":"Matter","version":"{{version}}","dllAssetName":"Reeve.Plugins.Matter.dll","builds":[{{Build(10, floor)}},{{Build(11, floor)}}]{{DeclaredMember(declared)}}}""";

    private static string Flat(string version, string floor, bool declared = true) =>
        $$"""{"pluginTypeId":"matter","displayName":"Matter","version":"{{version}}","dllAssetName":"Reeve.Plugins.Matter.dll","sha256":"{{Hash}}","minSdkVersion":"{{floor}}"{{DeclaredMember(declared)}}}""";

    private static PluginRepositoryRelease Release(string version, string manifest) => new(
        Guid.NewGuid(), Guid.NewGuid(), version, DateTimeOffset.UnixEpoch, manifest, $"oci://x:{version}", Hash,
        isYanked: false, DateTimeOffset.UnixEpoch);

    private static AutoUpdateHostPick Pick(CompatibilityEnforcementMode mode, params PluginRepositoryRelease[] releases)
    {
        return AutoUpdateHostGate.Pick(PluginAutoUpdateMode.FollowLatestMinor, Baseline, releases, "matter", Host(mode));
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void A_newest_release_above_the_host_floor_gives_way_to_the_newest_one_the_host_can_load(CompatibilityEnforcementMode mode)
    {
        var pick = Pick(mode,
            Release("7.16.2", DualBuild("7.16.2", "1.3.0")),
            Release("7.17.0", DualBuild("7.17.0", "1.5.0")));

        pick.Candidate.Should().Be("7.16.2");
        pick.HeldVersion.Should().Be("7.17.0");
        pick.HeldBy!.Value.Reason.Should().Be("sdk_too_old");
        pick.HeldBy.Value.Detail.Should().Contain("1.5.0").And.Contain(HostSdkVersion);
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void With_no_release_the_host_can_load_nothing_is_picked_and_the_newest_is_held(CompatibilityEnforcementMode mode)
    {
        var pick = Pick(mode, Release("7.17.0", DualBuild("7.17.0", "1.5.0")));

        pick.Candidate.Should().BeNull();
        pick.HeldVersion.Should().Be("7.17.0");
        pick.HeldBy!.Value.Reason.Should().Be("sdk_too_old");
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void A_flat_manifest_floor_above_the_host_is_held_too(CompatibilityEnforcementMode mode)
    {
        var pick = Pick(mode, Release("7.17.0", Flat("7.17.0", "1.5.0")));

        pick.Candidate.Should().BeNull();
        pick.HeldBy!.Value.Reason.Should().Be("sdk_too_old");
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void A_release_built_only_for_a_newer_runtime_is_held_for_the_runtime(CompatibilityEnforcementMode mode)
    {
        var netElevenOnly = $$"""{"pluginTypeId":"matter","displayName":"Matter","version":"7.17.0","dllAssetName":"Reeve.Plugins.Matter.dll","builds":[{{Build(11, "1.0.0")}}]{{DeclaredMember(true)}}}""";

        var pick = Pick(mode, Release("7.17.0", netElevenOnly));

        pick.Candidate.Should().BeNull();
        pick.HeldBy!.Value.Reason.Should().Be("target_framework_unsupported");
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void A_newest_release_the_host_satisfies_is_taken_with_no_hold(CompatibilityEnforcementMode mode)
    {
        var pick = Pick(mode,
            Release("7.16.2", DualBuild("7.16.2", "1.3.0")),
            Release("7.17.0", DualBuild("7.17.0", "1.4.0")));

        pick.Should().Be(new AutoUpdateHostPick("7.17.0", null, null));
    }

    [Theory]
    [InlineData(CompatibilityEnforcementMode.Enforce)]
    [InlineData(CompatibilityEnforcementMode.Warn)]
    public void An_auto_update_does_not_pick_a_release_without_a_declaration(CompatibilityEnforcementMode mode)
    {
        var pick = Pick(mode,
            Release("7.16.2", Flat("7.16.2", "1.3.0")),
            Release("7.17.0", Flat("7.17.0", "1.3.0", declared: false)));

        pick.Should().Be(new AutoUpdateHostPick("7.16.2", null, null),
            "the release without a declaration is neither picked nor held, so no pass refuses it again");
    }

    [Fact]
    public void A_release_without_a_declaration_alone_leaves_nothing_to_pick_and_nothing_held()
    {
        var pick = Pick(CompatibilityEnforcementMode.Enforce, Release("7.17.0", DualBuild("7.17.0", "1.3.0", declared: false)));

        pick.Should().Be(AutoUpdateHostPick.Nothing);
    }

    [Fact]
    public void Warn_still_lets_an_operator_install_the_release_auto_update_holds()
    {
        var host = Host(CompatibilityEnforcementMode.Warn);
        var manifest = DualBuild("7.17.0", "1.5.0");

        PluginReleaseManifest.HostRefusal(manifest, "matter", "7.17.0", host, unattended: false).Should().BeNull();
        PluginReleaseManifest.HostRefusal(manifest, "matter", "7.17.0", host, unattended: true).Should().NotBeNull();
    }

    [Fact]
    public void Only_a_park_made_of_host_refusals_reads_as_a_host_hold()
    {
        var held = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "matter", Guid.NewGuid(), Baseline, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        held.SetPendingApproval("7.17.0", AutoUpdateHostGate.HoldAnomaliesJson("sdk_too_old", upgradeHostCures: true), DateTimeOffset.UnixEpoch);
        var anomalous = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "matter", Guid.NewGuid(), Baseline, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        anomalous.SetPendingApproval("7.17.0",
            """[{"Code":"sdk_too_old","UpgradeHostCures":true},{"Code":"signing_key_changed"}]""", DateTimeOffset.UnixEpoch);

        AutoUpdateHostGate.IsHostHold(held).Should().BeTrue();
        AutoUpdateHostGate.IsHostHold(anomalous).Should().BeFalse();
        var heldDto = PluginMarketplaceService.ToDto(held);
        heldDto.PendingApprovalIsRefusalHold.Should().BeTrue();
        heldDto.PendingApprovalHoldCuredByUpgrade.Should().BeTrue();
        var anomalousDto = PluginMarketplaceService.ToDto(anomalous);
        anomalousDto.PendingApprovalIsRefusalHold.Should().BeFalse();
        anomalousDto.PendingApprovalHoldCuredByUpgrade.Should().BeFalse();
    }
    [Theory]
    [InlineData("2.0.0", true)]
    [InlineData("0.9.0", false)]
    public void A_major_mismatch_is_a_host_hold_only_when_the_plugin_is_built_for_a_newer_major(string floor, bool cured)
    {
        var refusal = PluginReleaseManifest.HostRefusal(
            Flat("7.17.0", floor), "matter", "7.17.0", Host(CompatibilityEnforcementMode.Enforce), unattended: true)!.Value;
        var parked = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "matter", Guid.NewGuid(), Baseline, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        parked.SetPendingApproval("7.17.0", AutoUpdateHostGate.HoldAnomaliesJson(refusal.Reason, refusal.UpgradeHostCures), DateTimeOffset.UnixEpoch);

        refusal.Reason.Should().Be("sdk_major_mismatch");
        AutoUpdateHostGate.IsHostHold(parked).Should().Be(cured);
        var dto = PluginMarketplaceService.ToDto(parked);
        dto.PendingApprovalIsRefusalHold.Should().BeTrue();
        dto.PendingApprovalHoldCuredByUpgrade.Should().Be(cured);
    }

    [Fact]
    public void A_missing_floor_is_a_hold_no_host_upgrade_cures()
    {
        var parked = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), "matter", Guid.NewGuid(), Baseline, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch);
        parked.SetPendingApproval("7.17.0", AutoUpdateHostGate.HoldAnomaliesJson("sdk_floor_missing", upgradeHostCures: false), DateTimeOffset.UnixEpoch);

        var dto = PluginMarketplaceService.ToDto(parked);

        dto.PendingApprovalIsRefusalHold.Should().BeTrue();
        dto.PendingApprovalHoldCuredByUpgrade.Should().BeFalse();
    }

    [Fact]
    public void A_release_of_an_executable_without_a_build_for_the_host_gives_way_to_one_that_has_it()
    {
        var own = HostRuntimeVersion.Current.RuntimeIdentifier!;
        var other = own == NativePackage.X64 ? NativePackage.Arm64 : NativePackage.X64;
        var both = new NativePackage { Version = "7.16.2" }.Built().Manifest();
        var otherOnly = new NativePackage { Version = "7.17.0", RuntimeIdentifiers = [other] }.Built().Manifest();

        var pick = AutoUpdateHostGate.Pick(
            PluginAutoUpdateMode.FollowLatestMinor, Baseline, [Release("7.16.2", both), Release("7.17.0", otherOnly)],
            NativePackage.TypeId, HostRuntimeVersion.Current);

        pick.Candidate.Should().Be("7.16.2");
        pick.HeldVersion.Should().Be("7.17.0");
        pick.HeldBy!.Value.Reason.Should().Be("runtime_identifier_unsupported");
        pick.HeldBy.Value.Detail.Should().Contain(other).And.Contain(own);
        pick.HeldBy.Value.UpgradeHostCures.Should().BeFalse();
    }
}
