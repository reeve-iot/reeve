using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceHostRefusalTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static string Build(int framework, string floor) =>
        $$"""{"targetFramework":"net{{framework}}.0","sha256":"{{Hash}}","minSdkVersion":"{{floor}}"}""";

    private static string Listed(params string[] builds) =>
        $$"""{"pluginTypeId":"p","version":"1.0.0","dllAssetName":"P.dll","builds":[{{string.Join(",", builds)}}]}""";

    private static SemVer Sdk => LoadedSdkVersion.Current;

    private static string FloorMet => $"{Sdk.Major}.0.0";

    private static string FloorTooNew => $"{Sdk.Major}.{Sdk.Minor + 5}.0";

    private static string FloorOtherMajor => $"{Sdk.Major + 8}.0.0";

    private static (string Reason, string Detail)? Refusal(string manifest, int runtime)
    {
        var enforcer = Substitute.For<ICompatibilityEnforcer>();
        return PluginRepositoryService.HostRefusal(manifest, "p", "1.0.0", new HostRuntimeVersion(runtime), enforcer, unattended: false);
    }

    [Fact]
    public void A_list_none_of_whose_frameworks_the_runtime_runs_is_refused_before_download_naming_the_runtime()
    {
        var refusal = Refusal(Listed(Build(11, FloorMet)), runtime: 10);

        refusal!.Value.Reason.Should().Be("target_framework_unsupported");
        refusal.Value.Detail.Should().Contain(".NET 11");
    }

    [Fact]
    public void The_floor_named_is_the_selected_builds_not_the_lowest_across_all_builds()
    {
        var refusal = Refusal(Listed(Build(10, FloorTooNew), Build(11, FloorMet)), runtime: 10);

        refusal!.Value.Reason.Should().Be("sdk_too_old");
        refusal.Value.Detail.Should().Contain(FloorTooNew).And.NotContain($"SDK {FloorMet}");
    }

    [Fact]
    public void A_list_with_a_build_the_host_can_run_is_not_refused_even_if_another_build_is_out_of_reach()
    {
        Refusal(Listed(Build(10, FloorMet), Build(11, FloorOtherMajor)), runtime: 10).Should().BeNull();
    }

    [Fact]
    public void A_malformed_list_is_left_to_the_install_checks_that_name_the_malformation()
    {
        Refusal("""{"pluginTypeId":"p","builds":[]}""", runtime: 10).Should().BeNull();
    }

    [Fact]
    public void A_flat_release_is_judged_by_its_sdk_floor()
    {
        Flat(FloorOtherMajor)!.Value.Reason.Should().Be("sdk_major_mismatch");
        Flat(FloorOtherMajor)!.Value.Detail.Should().Contain($"SDK {Sdk.Major + 8}.x");
        Flat(FloorTooNew)!.Value.Reason.Should().Be("sdk_too_old");
        Flat(FloorTooNew)!.Value.Detail.Should().Contain(FloorTooNew);
        Flat(FloorMet).Should().BeNull();
    }

    private static (string Reason, string Detail)? Flat(string floor) =>
        PluginRepositoryService.HostRefusal(
            $$"""{"pluginTypeId":"p","dllAssetName":"P.dll","minSdkVersion":"{{floor}}"}""", "p", "1.0.0",
            new HostRuntimeVersion(10), Substitute.For<ICompatibilityEnforcer>(), unattended: false);

    [Fact]
    public void A_wasm_release_is_judged_by_its_sdk_floor_at_install()
    {
        string Wasm(string? floor) =>
            $$"""{"pluginTypeId":"p","loader":"wasm","moduleAssetName":"p.wasm"{{(floor is null ? "" : $",\"minSdkVersion\":\"{floor}\"")}}}""";

        Refusal(Wasm(null), runtime: 10)!.Value.Reason.Should().Be("sdk_floor_missing");
        Refusal(Wasm(FloorOtherMajor), runtime: 10)!.Value.Reason.Should().Be("sdk_major_mismatch");
        Refusal(Wasm(FloorMet), runtime: 10).Should().BeNull();
    }

    [Fact]
    public void An_attended_install_in_warn_mode_admits_a_too_old_wasm_floor_and_an_unattended_one_refuses_it()
    {
        var manifest =
            $$"""{"pluginTypeId":"p","loader":"wasm","moduleAssetName":"p.wasm","minSdkVersion":"{{FloorTooNew}}"}""";
        var warn = new HostRuntimeVersion(10, WarnOnFloor: true);
        var enforcer = Substitute.For<ICompatibilityEnforcer>();

        PluginRepositoryService.HostRefusal(manifest, "p", "1.0.0", warn, enforcer, unattended: false)
            .Should().BeNull();
        PluginRepositoryService.HostRefusal(manifest, "p", "1.0.0", warn, enforcer, unattended: true)!.Value.Reason
            .Should().Be("sdk_too_old");
    }
}
