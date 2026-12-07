using AwesomeAssertions;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

public sealed class PluginBuildSelectorTests
{
    private static PluginBuildDeclaration Build(string framework, string? floor) =>
        new(framework, new string('a', 64), null, CompatibilityRange.Parse(floor, null));

    private static SemVer V(string version) => SemVer.TryParse(version, out var parsed) ? parsed : throw new ArgumentException(version);

    private static string? Chosen(PluginBuildSelection selection) =>
        (selection as PluginBuildSelection.Selected)?.Build.TargetFramework;

    [Fact]
    public void Row_1_a_net10_build_loads_on_a_net10_host()
    {
        var selection = PluginBuildSelector.Select([Build("net10.0", "7.5.0")], 10, V("7.6.0"), warnOnFloor: false);

        Chosen(selection).Should().Be("net10.0");
    }

    [Fact]
    public void Row_2_a_net10_host_loads_net10_when_net11_is_also_offered()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.5.0"), Build("net11.0", "8.0.0")], 10, V("9.0.0"), warnOnFloor: false);

        Chosen(selection).Should().Be("net10.0");
    }

    [Fact]
    public void Row_3_a_net11_host_that_meets_the_net11_floor_loads_net11()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.5.0"), Build("net11.0", "8.0.0")], 11, V("8.0.0"), warnOnFloor: false);

        Chosen(selection).Should().Be("net11.0");
    }

    [Fact]
    public void Row_4_a_net11_host_below_the_net11_floor_loads_net10()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.5.0"), Build("net11.0", "8.0.0")], 11, V("7.9.0"), warnOnFloor: false);

        Chosen(selection).Should().Be("net10.0");
    }

    [Fact]
    public void Row_5_a_net12_host_that_meets_both_floors_loads_the_highest_available_framework()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.5.0"), Build("net11.0", "8.0.0")], 12, V("9.0.0"), warnOnFloor: false);

        Chosen(selection).Should().Be("net11.0");
    }

    [Fact]
    public void Row_6_a_net10_host_refuses_a_release_that_only_has_net11()
    {
        var selection = PluginBuildSelector.Select([Build("net11.0", "8.0.0")], 10, V("9.0.0"), warnOnFloor: false);

        selection.Should().BeEquivalentTo(new PluginBuildSelection.Refused(
            PluginEntryRefusal.TargetFrameworkUnsupported, 11, null));
    }

    [Fact]
    public void Row_7_a_net10_host_below_the_only_floor_is_refused_naming_the_floor()
    {
        var selection = PluginBuildSelector.Select([Build("net10.0", "7.5.0")], 10, V("7.4.0"), warnOnFloor: false);

        selection.Should().BeEquivalentTo(new PluginBuildSelection.Refused(
            PluginEntryRefusal.MinBackendVersion, null, V("7.5.0")));
    }

    [Fact]
    public void The_framework_refusal_names_the_lowest_framework_the_release_offers()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net12.0", null), Build("net11.0", null)], 10, V("9.0.0"), warnOnFloor: false);

        selection.Should().BeEquivalentTo(new PluginBuildSelection.Refused(
            PluginEntryRefusal.TargetFrameworkUnsupported, 11, null));
    }

    [Fact]
    public void The_floor_refusal_names_the_lowest_floor_among_the_candidates_not_among_all_builds()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.8.0"), Build("net11.0", "7.5.0")], 10, V("7.0.0"), warnOnFloor: false);

        selection.Should().BeEquivalentTo(new PluginBuildSelection.Refused(
            PluginEntryRefusal.MinBackendVersion, null, V("7.8.0")));
    }

    [Fact]
    public void With_several_candidates_the_floor_refusal_names_the_lowest_floor_among_them()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.8.0"), Build("net11.0", "8.0.0")], 11, V("7.0.0"), warnOnFloor: false);

        selection.Should().BeEquivalentTo(new PluginBuildSelection.Refused(
            PluginEntryRefusal.MinBackendVersion, null, V("7.8.0")));
    }

    [Fact]
    public void Frameworks_compare_as_numbers_so_net100_ranks_above_net99()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net99.0", null), Build("net100.0", null), Build("net9.0", null)], 120, V("1.0.0"), warnOnFloor: false);

        Chosen(selection).Should().Be("net100.0");
    }

    [Fact]
    public void The_order_in_which_builds_are_declared_does_not_change_the_choice()
    {
        var builds = new[] { Build("net10.0", null), Build("net11.0", null), Build("net12.0", null) };

        foreach (var order in new[] { builds, builds.Reverse().ToArray(), new[] { builds[1], builds[2], builds[0] } })
            Chosen(PluginBuildSelector.Select(order, 12, V("9.0.0"), warnOnFloor: false)).Should().Be("net12.0");
    }

    [Fact]
    public void Warn_mode_loads_the_highest_candidate_with_a_warning_when_no_build_meets_its_floor()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.8.0"), Build("net11.0", "8.0.0")], 11, V("7.0.0"), warnOnFloor: true);

        selection.Should().BeOfType<PluginBuildSelection.Selected>()
            .Which.Should().Match<PluginBuildSelection.Selected>(s =>
                s.Build.TargetFramework == "net11.0" && s.UnmetFloor == V("8.0.0"));
    }

    [Fact]
    public void Warn_mode_still_prefers_a_build_that_meets_its_floor()
    {
        var selection = PluginBuildSelector.Select(
            [Build("net10.0", "7.0.0"), Build("net11.0", "8.0.0")], 11, V("7.5.0"), warnOnFloor: true);

        selection.Should().BeOfType<PluginBuildSelection.Selected>()
            .Which.Should().Match<PluginBuildSelection.Selected>(s => s.Build.TargetFramework == "net10.0" && s.UnmetFloor == null);
    }

    [Fact]
    public void Warn_mode_does_not_reach_the_framework_refusal()
    {
        var selection = PluginBuildSelector.Select([Build("net11.0", "8.0.0")], 10, V("1.0.0"), warnOnFloor: true);

        selection.Should().BeOfType<PluginBuildSelection.Refused>()
            .Which.Code.Should().Be(PluginEntryRefusal.TargetFrameworkUnsupported);
    }

    [Fact]
    public void A_build_without_a_floor_is_met_by_every_host()
    {
        Chosen(PluginBuildSelector.Select([Build("net10.0", null)], 10, V("0.0.1"), warnOnFloor: false)).Should().Be("net10.0");
    }

    [Fact]
    public void A_flat_build_has_no_declared_framework_and_its_floor_stays_with_the_compatibility_gates()
    {
        var flat = new PluginBuildDeclaration(null, null, null, CompatibilityRange.Parse("9.0.0", null));

        var selection = PluginBuildSelector.Select([flat], 10, V("7.0.0"), warnOnFloor: false);

        selection.Should().BeOfType<PluginBuildSelection.Selected>("the framework of a flat build is judged from its DLL, its range by the gates");
    }

    [Fact]
    public void An_unknown_host_version_judges_no_floor()
    {
        Chosen(PluginBuildSelector.Select([Build("net10.0", "99.0.0")], 10, hostVersion: null, warnOnFloor: false))
            .Should().Be("net10.0");
    }

    [Fact]
    public void No_builds_at_all_is_an_invalid_manifest()
    {
        PluginBuildSelector.Select([], 10, V("1.0.0"), warnOnFloor: false).Should()
            .BeEquivalentTo(new PluginBuildSelection.Refused(PluginEntryRefusal.InvalidManifest, null, null));
    }
}
