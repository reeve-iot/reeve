using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ParseManifestHostsTests
{
    private static string Manifest(string extra = "") => $$"""
    {
      "pluginTypeId": "acme.thermostat",
      "version": "1.0.0",
      "displayName": "Acme Thermostat",
      "dllAssetName": "Acme.Thermostat.dll",
      "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
      "capabilities": ["output"]
      {{extra}}
    }
    """;
    private static PluginRepositoryService.ManifestDocument Parse(string extra = "") =>
        PluginRepositoryService.ParseManifest(Manifest(extra));

    [Fact] public void Valid_host_patterns_parse_with_http_outbound()
    {
        var m = Parse(""", "permissions": ["http.outbound"], "hosts": ["api.spotify.com","*.spotify.com","**.googleapis.com:443"]""");
        m.Permissions.Hosts.Should().BeEquivalentTo(new[] { "api.spotify.com", "*.spotify.com", "**.googleapis.com:443" });
    }

    [Theory]
    [InlineData(", \"permissions\": [\"cache\"], \"hosts\": [\"api.spotify.com\"]", "http.outbound")]
    [InlineData(", \"permissions\": [\"http.outbound\"]", "hosts")]
    public void The_hosts_axis_and_http_outbound_must_be_declared_together(string extra, string fragment)
    {
        var act = () => Parse(extra);
        act.Should().Throw<PluginInstallFailedException>().Which.Message.Should().Contain(fragment);
    }

    [Fact] public void Sole_any_host_sentinel_is_accepted()
        => Parse(""", "permissions": ["http.outbound"], "hosts": ["*"]""").Permissions.Hosts.Should().ContainSingle().Which.Should().Be("*");

    [Fact] public void Any_host_sentinel_mixed_with_specifics_is_rejected()
    {
        var act = () => Parse(""", "permissions": ["http.outbound"], "hosts": ["*","api.spotify.com"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Theory]
    [InlineData(""", "permissions": ["http.outbound"], "hosts": ["*"]""")]
    [InlineData(""", "permissions": ["mqtt.outbound"], "hosts": ["*"]""")]
    [InlineData(""", "permissions": ["cache"]""")]
    public void A_manifest_that_still_carries_allowsPrivateHosts_parses_as_if_it_did_not(string permissions)
    {
        var without = Parse(permissions).Permissions;

        var with = Parse(permissions + ", \"allowsPrivateHosts\": true").Permissions;

        with.Should().BeEquivalentTo(without);
    }

    [Theory] [InlineData("api.**.com")] [InlineData("**")]
    public void Malformed_host_token_is_rejected(string token)
    {
        var act = () => Parse($$""", "permissions": ["http.outbound"], "hosts": ["{{token}}"]""");
        act.Should().Throw<PluginInstallFailedException>();
    }

    [Fact] public void Comma_in_host_token_is_rejected()
    {
        var act = () => Parse(""", "permissions": ["http.outbound"], "hosts": ["a.com,b.com"]""");
        act.Should().Throw<PluginInstallFailedException>().Which.Message.Should().Contain("comma");
    }

    [Fact] public void Oversized_host_list_is_rejected()
    {
        var many = string.Join(",", Enumerable.Range(0, 200).Select(i => $"\"h{i}.example.com\""));
        var act = () => Parse($$""", "permissions": ["http.outbound"], "hosts": [{{many}}]""");
        act.Should().Throw<PluginInstallFailedException>();
    }
}
