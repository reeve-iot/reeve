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

    private static HostRuntimeVersion Host(int runtime, string version) =>
        new(runtime, SemVer.TryParse(version, out var parsed) ? parsed : null);

    private static (string Reason, string Detail)? Refusal(string manifest, int runtime, string host)
    {
        var enforcer = Substitute.For<ICompatibilityEnforcer>();
        return PluginRepositoryService.HostRefusal(manifest, "p", "1.0.0", Host(runtime, host), enforcer, unattended: false);
    }

    [Fact]
    public void A_list_none_of_whose_frameworks_the_runtime_runs_is_refused_before_download_naming_the_runtime()
    {
        var refusal = Refusal(Listed(Build(11, "1.0.0")), runtime: 10, host: "9.0.0");

        refusal!.Value.Reason.Should().Be("target_framework_unsupported");
        refusal.Value.Detail.Should().Contain(".NET 11");
    }

    [Fact]
    public void The_floor_named_is_the_selected_builds_not_the_lowest_across_all_builds()
    {
        var refusal = Refusal(Listed(Build(10, "1.9.0"), Build(11, "1.0.0")), runtime: 10, host: "0.5.0");

        refusal!.Value.Reason.Should().Be("sdk_too_old");
        refusal.Value.Detail.Should().Contain("1.9.0").And.NotContain("SDK 1.0.0");
    }

    [Fact]
    public void A_list_with_a_build_the_host_can_run_is_not_refused_even_if_another_build_is_out_of_reach()
    {
        Refusal(Listed(Build(10, "1.0.0"), Build(11, "99.0.0")), runtime: 10, host: "1.0.0").Should().BeNull();
    }

    [Fact]
    public void A_malformed_list_is_left_to_the_install_checks_that_name_the_malformation()
    {
        Refusal("""{"pluginTypeId":"p","builds":[]}""", runtime: 10, host: "1.0.0").Should().BeNull();
    }

    [Theory]
    [InlineData("9.0.0", "sdk_major_mismatch", "SDK 9.x")]
    [InlineData("1.9.0", "sdk_too_old", "1.9.0")]
    public void A_flat_release_is_judged_by_its_sdk_floor(string floor, string reason, string named)
    {
        var refusal = PluginRepositoryService.HostRefusal(
            $$"""{"pluginTypeId":"p","dllAssetName":"P.dll","minSdkVersion":"{{floor}}"}""", "p", "1.0.0",
            Host(10, "1.0.0"), Substitute.For<ICompatibilityEnforcer>(), unattended: false);

        refusal!.Value.Reason.Should().Be(reason);
        refusal.Value.Detail.Should().Contain(named);
    }
}
