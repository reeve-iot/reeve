using AwesomeAssertions;
using Reeve.Application.Configuration;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedMediaPlaneTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    private static string Document(bool webRtc, bool fmp4, bool transcoding, bool forceTranscode) =>
        $$"""{ "Managed": { "MediaPlane": { "WebRtc": {{Json(webRtc)}}, "Fmp4": {{Json(fmp4)}}, "Transcoding": {{Json(transcoding)}}, "ForceTranscode": {{Json(forceTranscode)}} } } }""";

    private static string Json(bool value) => value ? "true" : "false";

    [Fact]
    public void An_empty_section_offers_every_rung_and_does_not_force_re_encoding()
    {
        var options = new ManagedMediaPlaneOptions();

        ManagedMediaPlane.Validate(options).Should().BeEmpty();

        ManagedMediaPlane.Build(options).Should().Be(new StoredMediaPlaneSwitches(true, true, true, false));
    }

    [Fact]
    public void A_switch_left_out_keeps_its_default_while_the_declared_ones_are_taken()
    {
        var options = new ManagedMediaPlaneOptions { WebRtc = false, Transcoding = false };

        ManagedMediaPlane.Build(options).Should().Be(new StoredMediaPlaneSwitches(false, true, false, false));
    }

    [Fact]
    public void Forced_re_encoding_is_refused_only_while_transcoding_is_off()
    {
        ManagedMediaPlane.Validate(new ManagedMediaPlaneOptions { Transcoding = false, ForceTranscode = true })
            .Should().ContainSingle().Which.Should().StartWith("ForceTranscode");
        ManagedMediaPlane.Validate(new ManagedMediaPlaneOptions { ForceTranscode = true }).Should().BeEmpty();
    }

    [Fact]
    public async Task The_declared_switches_are_what_the_feature_serves_after_boot_and_the_feature_is_listed_as_managed()
    {
        harness.Write("media-plane.json", Document(webRtc: true, fmp4: true, transcoding: true, forceTranscode: false));
        harness.BootMediaPlane();

        await harness.ValidateAsync();

        harness.MediaPlane.TryGet().Should().Be(new StoredMediaPlaneSwitches(true, true, true, false));
        harness.MediaPlane.IsManaged.Should().BeTrue();
        harness.ManagedFeatures.Keys.Should().Equal(FeatureKeys.MediaPlane);
    }

    [Fact]
    public async Task A_managed_feature_refuses_a_write()
    {
        harness.Write("media-plane.json", Document(true, true, true, false));
        harness.BootMediaPlane();
        await harness.ValidateAsync();

        var write = () => harness.MediaPlane.EnsureWritable();

        write.Should().Throw<FeatureManagedException>().Which.Feature.Should().Be(FeatureKeys.MediaPlane);
    }

    [Fact]
    public async Task A_changed_file_replaces_the_switches_without_a_restart()
    {
        harness.Write("media-plane.json", Document(true, true, true, false));
        harness.BootMediaPlane();
        await harness.ValidateAsync();

        harness.Write("media-plane.json", Document(webRtc: false, fmp4: true, transcoding: true, forceTranscode: true));
        harness.Poll();

        harness.MediaPlane.TryGet().Should().Be(new StoredMediaPlaneSwitches(false, true, true, true));
        harness.Error.Should().BeNull();
    }

    [Fact]
    public async Task An_invalid_change_after_boot_keeps_the_last_valid_switches_and_reports()
    {
        harness.Write("media-plane.json", Document(true, true, true, false));
        harness.BootMediaPlane();
        await harness.ValidateAsync();

        harness.Write("media-plane.json", Document(webRtc: false, fmp4: false, transcoding: false, forceTranscode: true));
        harness.Poll();

        harness.MediaPlane.TryGet().Should().Be(new StoredMediaPlaneSwitches(true, true, true, false));
        harness.Error!.Feature.Should().Be(FeatureKeys.MediaPlane);
    }

    [Theory]
    [InlineData("""{ "Managed": { "MediaPlane": { "WebRTC": true, "Fmp4": true, "Transcode": true } } }""", "Transcode")]
    [InlineData("""{ "Managed": { "MediaPlane": { "Transcoding": false, "ForceTranscode": true } } }""", "ForceTranscode")]
    [InlineData("""{ "Managed": { "MediaPlane": { "WebRtc": "sometimes" } } }""", "Managed:MediaPlane")]
    public async Task A_section_that_cannot_be_applied_stops_the_boot_and_says_why(string document, string named)
    {
        harness.Write("media-plane.json", document);
        harness.BootMediaPlane();

        var boot = () => harness.ValidateAsync();

        var thrown = await boot.Should().ThrowAsync<ManagedConfigurationException>();
        thrown.Which.Reasons.Should().ContainSingle().Which.Should().Contain(named);
    }
}
