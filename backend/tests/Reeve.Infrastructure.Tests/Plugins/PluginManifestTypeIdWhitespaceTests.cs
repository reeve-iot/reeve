using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManifestTypeIdWhitespaceTests
{
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";

    private static string Manifest(string pluginTypeIdJsonValue, string displayNameJsonValue = "Hello World Plugin") =>
        $$"""
          {
            "pluginTypeId": "{{pluginTypeIdJsonValue}}",
            "version": "1.0.0",
            "displayName": "{{displayNameJsonValue}}",
            "dllAssetName": "HelloWorldPlugin.dll",
            "sha256": "{{Sha256}}"
          }
          """;

    [Theory]
    [InlineData(" acme.foo")]
    [InlineData("acme.foo ")]
    [InlineData("  acme.foo  ")]
    [InlineData("\tacme.foo")]
    [InlineData("acme.foo\n")]
    [InlineData("\u00a0acme.foo")]
    public void IsPadded_is_true_for_an_id_storage_would_alter(string pluginTypeId)
    {
        PluginTypeIdRule.IsPadded(pluginTypeId).Should().BeTrue();
    }

    [Theory]
    [InlineData("acme.foo")]
    [InlineData("Acme.Foo")]
    [InlineData("acme foo")]
    [InlineData("a\u200bcme.foo")]
    [InlineData(null)]
    public void IsPadded_is_false_for_an_id_storage_would_keep_verbatim(string? pluginTypeId)
    {
        PluginTypeIdRule.IsPadded(pluginTypeId).Should().BeFalse();
    }

    [Theory]
    [InlineData(" acme.foo")]
    [InlineData("acme.foo ")]
    [InlineData("\\tacme.foo")]
    [InlineData("acme.foo\\n")]
    [InlineData("\\u00a0acme.foo")]
    public void ParseManifest_reads_a_padded_id_as_the_value_storage_holds(string paddedJsonValue)
    {
        var manifest = PluginRepositoryService.ParseManifest(Manifest(paddedJsonValue));

        manifest.PluginTypeId.Should().Be("acme.foo");
        manifest.PluginTypeIdWasPadded.Should().BeTrue("the install path refuses on this flag");
    }

    [Fact]
    public void ParseManifest_does_not_flag_an_unpadded_id()
    {
        var manifest = PluginRepositoryService.ParseManifest(Manifest("acme.foo"));

        manifest.PluginTypeId.Should().Be("acme.foo");
        manifest.PluginTypeIdWasPadded.Should().BeFalse();
    }

    [Fact]
    public void ParseManifest_preserves_the_case_of_the_pluginTypeId()
    {
        PluginRepositoryService.ParseManifest(Manifest("Acme.Foo")).PluginTypeId.Should().Be("Acme.Foo");
    }

    [Fact]
    public void ParseManifest_accepts_a_padded_displayName()
    {
        var manifest = PluginRepositoryService.ParseManifest(Manifest("acme.foo", "  Hello World Plugin  "));

        manifest.DisplayName.Should().Be("  Hello World Plugin  ");
        manifest.PluginTypeIdWasPadded.Should().BeFalse();
    }

    [Theory]
    [InlineData(" instances")]
    [InlineData("instances ")]
    [InlineData("\tOAuth\n")]
    public void Reserved_route_segment_guard_sees_through_padding(string pluginTypeId)
    {
        PluginRepositoryService.IsReservedPluginTypeId(pluginTypeId).Should().BeTrue();
    }

    [Theory]
    [InlineData(" acme.foo ")]
    [InlineData("\tinstances-extra")]
    public void Reserved_route_segment_guard_does_not_reserve_a_padded_ordinary_id(string pluginTypeId)
    {
        PluginRepositoryService.IsReservedPluginTypeId(pluginTypeId).Should().BeFalse();
    }

    [Theory]
    [InlineData(" acme.foo ", "acme.foo")]
    [InlineData("\\tacme.foo\\n", "acme.foo")]
    public void Marketplace_TryParseManifest_trims_the_pluginTypeId(string paddedJsonValue, string expected)
    {
        var parsed = PluginMarketplaceService.TryParseManifest(Manifest(paddedJsonValue));

        parsed.Should().NotBeNull("the marketplace parser is tolerant and never rejects a sync");
        parsed!.PluginTypeId.Should().Be(expected,
            "it is compared raw against PluginInstance.PluginTypeId, which is stored trimmed");
    }

    [Fact]
    public void Marketplace_TryParseManifest_preserves_case_and_leaves_other_fields_alone()
    {
        var parsed = PluginMarketplaceService.TryParseManifest(Manifest("Acme.Foo", "  Padded Name  "));

        parsed!.PluginTypeId.Should().Be("Acme.Foo");
        parsed.DisplayName.Should().Be("  Padded Name  ", "only the identity is normalized here");
    }

    [Fact]
    public void Marketplace_TryParseManifest_survives_a_manifest_with_no_pluginTypeId()
    {
        var parsed = PluginMarketplaceService.TryParseManifest(
            $$"""{"displayName": "No Id", "sha256": "{{Sha256}}"}""");

        parsed.Should().NotBeNull();
        parsed!.PluginTypeId.Should().BeNull();
    }
}
