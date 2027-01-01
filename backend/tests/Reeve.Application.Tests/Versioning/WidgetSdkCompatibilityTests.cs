using AwesomeAssertions;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;

namespace Reeve.Application.Tests.Versioning;

public sealed class WidgetSdkCompatibilityTests
{
    [Theory]
    [InlineData("""{"id":"clock"}""")]
    [InlineData("""{"id":"clock","minBackendVersion":"9.0.0","maxBackendVersion":"9.1.0"}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void A_manifest_without_a_floor_has_no_verdict(string? manifest)
    {
        WidgetSdkCompatibility.Judge(manifest, "Clock", Host("1.5.0")).Should().BeNull();
        WidgetSdkCompatibility.ManifestError(manifest).Should().BeNull();
    }

    [Theory]
    [InlineData("1.4.0", true, null)]
    [InlineData("1.5.0", true, null)]
    [InlineData("1.6.0", false, "sdk_too_old")]
    [InlineData("2.0.0", false, "sdk_major_mismatch")]
    [InlineData("0.5.0", false, "sdk_major_mismatch")]
    public void A_floor_is_judged_against_the_sdk_the_host_provides(string floor, bool compatible, string? reason)
    {
        var verdict = WidgetSdkCompatibility.Judge(Manifest(floor), "Clock", Host("1.5.0"))!;

        verdict.Compatible.Should().Be(compatible);
        verdict.Reason.Should().Be(reason);
        verdict.RequiredSdkVersion.Should().Be(floor);
        verdict.ProvidedSdkVersion.Should().Be("1.5.0");
    }

    [Theory]
    [InlineData("1.6.0", "Upgrade Reeve to a release that provides SDK 1.6.0.")]
    [InlineData("2.0.0", "Upgrade Reeve to a release that provides SDK 2.0.0.")]
    [InlineData("0.5.0", "Ask the widget's publisher for a release built for Reeve SDK 1.x.")]
    public void A_refusal_names_the_widget_both_versions_and_the_remedy(string floor, string remedy)
    {
        var message = WidgetSdkCompatibility.Judge(Manifest(floor), "Clock", Host("1.5.0"))!.Message;

        message.Should().Contain("'Clock'").And.Contain(floor).And.Contain("SDK 1.5.0").And.EndWith(remedy);
    }

    [Theory]
    [InlineData("1.6.0", true)]
    [InlineData("2.0.0", false)]
    public void Warn_mode_admits_only_a_floor_that_is_too_new_within_the_major(string floor, bool compatible)
    {
        var verdict = WidgetSdkCompatibility.Judge(Manifest(floor), "Clock", Host("1.5.0", warn: true))!;

        verdict.Compatible.Should().Be(compatible);
        verdict.Reason.Should().NotBeNull();
    }

    [Theory]
    [InlineData("""{"minSdkVersion":"1.0.0","minBackendVersion":"1.0.0"}""", "minBackendVersion")]
    [InlineData("""{"minSdkVersion":"1.0.0","maxBackendVersion":"2.0.0"}""", "maxBackendVersion")]
    [InlineData("""{"minSdkVersion":"latest"}""", "is not a version")]
    [InlineData("""{"minSdkVersion":2}""", "is not a version")]
    public void An_invalid_manifest_is_named_and_never_compatible(string manifest, string detail)
    {
        var verdict = WidgetSdkCompatibility.Judge(manifest, "Clock", Host("1.5.0", warn: true))!;

        WidgetSdkCompatibility.ManifestError(manifest).Should().Contain(detail);
        verdict.Compatible.Should().BeFalse();
        verdict.Reason.Should().Be("invalid_manifest");
        verdict.Message.Should().Contain(detail);
    }

    [Theory]
    [InlineData("minBackendVersion", "\"1.0.0\"")]
    [InlineData("maxBackendVersion", "\"2.0.0\"")]
    [InlineData("compatibility", "{\"minSdkVersion\":\"1.0.0\"}")]
    [InlineData("builds", "[]")]
    public void Another_requirement_beside_the_floor_is_refused_in_the_words_of_a_widget(string property, string value)
    {
        var error = WidgetSdkCompatibility.ManifestError($$"""{"minSdkVersion":"1.0.0","{{property}}":{{value}}}""");

        error.Should().Contain($"'{property}'").And.Contain("A widget that names the SDK it needs").And.NotContain("plugin");
    }

    [Fact]
    public void A_byte_order_mark_does_not_hide_the_floor()
    {
        WidgetSdkCompatibility.Judge('\uFEFF' + Manifest("1.6.0"), "Clock", Host("1.5.0"))!.Compatible.Should().BeFalse();
    }

    private static string Manifest(string floor) => $$"""{"id":"clock","minSdkVersion":"{{floor}}"}""";

    private static HostRuntimeVersion Host(string sdk, bool warn = false)
    {
        SemVer.TryParse(sdk, out var provided).Should().BeTrue();
        return new HostRuntimeVersion(Environment.Version.Major, WarnOnFloor: warn) { SdkVersion = provided };
    }
}
