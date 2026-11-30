using AwesomeAssertions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginConfigHostsTests
{
    [Theory]
    [InlineData(PluginConfigHostMode.Url, "http://192.168.1.20:8899/onvif", "192.168.1.20", 8899)]
    [InlineData(PluginConfigHostMode.Url, "http://192.168.1.20/onvif", "192.168.1.20", 80)]
    [InlineData(PluginConfigHostMode.Url, "https://broker.local", "broker.local", 443)]
    [InlineData(PluginConfigHostMode.Url, "mqtt://broker.local", "broker.local", 1883)]
    [InlineData(PluginConfigHostMode.Url, "mqtts://Broker.Local.", "broker.local", 8883)]
    [InlineData(PluginConfigHostMode.Url, "ws://broker.local/ws", "broker.local", 80)]
    [InlineData(PluginConfigHostMode.Url, "wss://broker.local/ws", "broker.local", 443)]
    [InlineData(PluginConfigHostMode.Url, "mqtt://broker.local:1884", "broker.local", 1884)]
    [InlineData(PluginConfigHostMode.Url, "rtsp://camera.local:8554/stream", "camera.local", 8554)]
    [InlineData(PluginConfigHostMode.Url, "http://user:secret@192.168.1.20:8080/x?token=t", "192.168.1.20", 8080)]
    [InlineData(PluginConfigHostMode.Url, "http://[fd00::20]:8080/", "fd00::20", 8080)]
    [InlineData(PluginConfigHostMode.Url, "https://[FD00:0:0::20]", "fd00::20", 443)]
    [InlineData(PluginConfigHostMode.Url, "  https://broker.local  ", "broker.local", 443)]
    [InlineData(PluginConfigHostMode.Url, "ftp://nas.local:21/share", "nas.local", 21)]
    [InlineData(PluginConfigHostMode.Url, "ldap://directory.local:389", "directory.local", 389)]
    [InlineData(PluginConfigHostMode.Url, "http://broker.local:80/", "broker.local", 80)]
    [InlineData(PluginConfigHostMode.Url, "http://broker.local:/", "broker.local", 80)]
    [InlineData(PluginConfigHostMode.Url, "http://user:p%40ss@broker.local:8080/", "broker.local", 8080)]
    [InlineData(PluginConfigHostMode.Url, "https://bücher.local/", "xn--bcher-kva.local", 443)]
    [InlineData(PluginConfigHostMode.Url, "http://[::ffff:192.168.1.20]:8080/", "192.168.1.20", 8080)]
    [InlineData(PluginConfigHostMode.Host, "192.168.1.20", "192.168.1.20", null)]
    [InlineData(PluginConfigHostMode.Host, "192.168.1.20:8899", "192.168.1.20", 8899)]
    [InlineData(PluginConfigHostMode.Host, "Camera.Local", "camera.local", null)]
    [InlineData(PluginConfigHostMode.Host, "camera.local:80", "camera.local", 80)]
    [InlineData(PluginConfigHostMode.Host, "localhost", "localhost", null)]
    [InlineData(PluginConfigHostMode.Host, "fd00::20", "fd00::20", null)]
    [InlineData(PluginConfigHostMode.Host, "[fd00::20]", "fd00::20", null)]
    [InlineData(PluginConfigHostMode.Host, "[fd00::20]:8080", "fd00::20", 8080)]
    [InlineData(PluginConfigHostMode.Host, "bücher.local", "xn--bcher-kva.local", null)]
    [InlineData(PluginConfigHostMode.Host, "camera.local.", "camera.local", null)]
    [InlineData(PluginConfigHostMode.Host, "camera.local.:8080", "camera.local", 8080)]
    [InlineData(PluginConfigHostMode.Host, "::ffff:192.168.1.20", "192.168.1.20", null)]
    [InlineData(PluginConfigHostMode.Host, "[::ffff:192.168.1.20]:8080", "192.168.1.20", 8080)]
    public void A_value_that_parses_in_its_mode_yields_its_host_and_port(
        PluginConfigHostMode mode, string value, string expectedHost, int? expectedPort)
    {
        PluginConfigHosts.TryParse(mode, value, out var host, out var port).Should().BeTrue();
        host.Should().Be(expectedHost);
        port.Should().Be(expectedPort);
    }

    [Theory]
    [InlineData(PluginConfigHostMode.Url, "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Url, "broker.local:1883")]
    [InlineData(PluginConfigHostMode.Url, "/onvif")]
    [InlineData(PluginConfigHostMode.Url, "foo://broker.local")]
    [InlineData(PluginConfigHostMode.Url, "file:///etc/passwd")]
    [InlineData(PluginConfigHostMode.Url, "http://*.example.com/")]
    [InlineData(PluginConfigHostMode.Url, "http://[fe80::1%25eth0]/")]
    [InlineData(PluginConfigHostMode.Url, "http://broker local/")]
    [InlineData(PluginConfigHostMode.Url, "rtsp://camera.local/stream")]
    [InlineData(PluginConfigHostMode.Url, "ftp://nas.local/share")]
    [InlineData(PluginConfigHostMode.Url, "http://broker.local:0/")]
    [InlineData(PluginConfigHostMode.Url, "rtsp://camera.local:0/stream")]
    [InlineData(PluginConfigHostMode.Host, "http://192.168.1.20")]
    [InlineData(PluginConfigHostMode.Host, "192.168.1.20/onvif")]
    [InlineData(PluginConfigHostMode.Host, "user@192.168.1.20")]
    [InlineData(PluginConfigHostMode.Host, "*.example.com")]
    [InlineData(PluginConfigHostMode.Host, "**.example.com")]
    [InlineData(PluginConfigHostMode.Host, "camera.local:0")]
    [InlineData(PluginConfigHostMode.Host, "camera.local:65536")]
    [InlineData(PluginConfigHostMode.Host, "camera.local:")]
    [InlineData(PluginConfigHostMode.Host, "camera.local:http")]
    [InlineData(PluginConfigHostMode.Host, "camera.local:+80")]
    [InlineData(PluginConfigHostMode.Host, "192.168.1")]
    [InlineData(PluginConfigHostMode.Host, "300.168.1.20")]
    [InlineData(PluginConfigHostMode.Host, "[fd00::20")]
    [InlineData(PluginConfigHostMode.Host, "[192.168.1.20]:80")]
    [InlineData(PluginConfigHostMode.Host, "fe80::1%2")]
    [InlineData(PluginConfigHostMode.Host, "-camera.local")]
    [InlineData(PluginConfigHostMode.Host, "camera..local")]
    [InlineData(PluginConfigHostMode.Host, "camera local")]
    public void A_value_that_does_not_parse_in_its_mode_is_refused(PluginConfigHostMode mode, string value)
    {
        PluginConfigHosts.TryParse(mode, value, out _, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(PluginConfigHostMode.Host, "192.168.1.20", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Host, "10.0.0.1:8080", "10.0.0.1")]
    [InlineData(PluginConfigHostMode.Host, "0.0.0.0", "0.0.0.0")]
    [InlineData(PluginConfigHostMode.Host, "192.168.1.20.", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Host, "::ffff:192.168.1.20", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Host, "[::ffff:192.168.1.20]:8080", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Url, "http://192.168.1.20/", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Url, "http://192.168.1.20./", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Url, "http://[::ffff:192.168.1.20]:8080/", "192.168.1.20")]
    [InlineData(PluginConfigHostMode.Url, "http://10.1.1.1/", "10.1.1.1")]
    [InlineData(PluginConfigHostMode.Host, "192.168.001.020", null)]
    [InlineData(PluginConfigHostMode.Host, "010.1.1.1", null)]
    [InlineData(PluginConfigHostMode.Host, "3232235796", null)]
    [InlineData(PluginConfigHostMode.Host, "0x7f.1", null)]
    [InlineData(PluginConfigHostMode.Host, "0x7f.0.0.1", null)]
    [InlineData(PluginConfigHostMode.Host, "127.1", null)]
    [InlineData(PluginConfigHostMode.Host, "１.２.３.４", null)]
    [InlineData(PluginConfigHostMode.Host, "::ffff:192.168.001.020", null)]
    [InlineData(PluginConfigHostMode.Host, "::ffff:0x7f.0.0.1", null)]
    [InlineData(PluginConfigHostMode.Url, "http://010.1.1.1/", null)]
    [InlineData(PluginConfigHostMode.Url, "http://192.168.001.020:8080/", null)]
    [InlineData(PluginConfigHostMode.Url, "http://0x7f.1/", null)]
    [InlineData(PluginConfigHostMode.Url, "http://3232235796/", null)]
    [InlineData(PluginConfigHostMode.Url, "http://1.2.3/", null)]
    [InlineData(PluginConfigHostMode.Url, "http://１.２.３.４/", null)]
    [InlineData(PluginConfigHostMode.Url, "http://[::ffff:010.1.1.1]/", null)]
    public void An_ipv4_address_is_accepted_only_in_its_canonical_dotted_quad_form(PluginConfigHostMode mode, string value, string? expectedHost)
    {
        var parsed = PluginConfigHosts.TryParse(mode, value, out var host, out _);

        parsed.Should().Be(expectedHost is not null);
        if (expectedHost is not null) host.Should().Be(expectedHost);
    }

    [Theory]
    [InlineData("192.168.1.20", false)]
    [InlineData("192.168.001.020", true)]
    [InlineData("0x7f.1", true)]
    public void A_non_canonical_ipv4_is_refused_on_save_and_reported_when_stored(string value, bool refused)
    {
        var config = new Dictionary<string, string> { ["OnvifHost"] = value };
        var save = () => PluginConfigHosts.RefuseInvalidOwnerValues(["config:OnvifHost:host"], config);

        if (refused) save.Should().Throw<PluginConfigFieldInvalidException>().Which.InvalidFields.Should().Equal("OnvifHost");
        else save.Should().NotThrow();
        PluginConfigHosts.Resolve(["config:OnvifHost:host"], config).InvalidFields.Should().HaveCount(refused ? 1 : 0);
    }

    [Fact]
    public void Resolution_reads_only_granted_config_tokens_and_skips_empty_fields()
    {
        var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OnvifHost"] = "192.168.1.20:8899",
            ["MqttUrl"] = "   ",
            ["Ungranted"] = "192.168.1.30",
        };

        var resolution = PluginConfigHosts.Resolve(
            ["api.example.com", "config:onvifhost:host", "config:MqttUrl:url", "config:Missing:host"], config);

        resolution.Hosts.Should().ContainSingle()
            .Which.Should().Be(new PluginConfigHost("OnvifHost", "192.168.1.20", 8899));
        resolution.InvalidFields.Should().BeEmpty("an empty or missing field adds nothing and is not an error");
    }

    [Fact]
    public void Resolution_reports_a_stored_value_that_does_not_parse_and_keeps_the_valid_ones()
    {
        var config = new Dictionary<string, string> { ["OnvifHost"] = "not a host", ["MqttUrl"] = "mqtt://broker.local" };

        var resolution = PluginConfigHosts.Resolve(["config:OnvifHost:host", "config:MqttUrl:url"], config);

        resolution.InvalidFields.Should().Equal("OnvifHost");
        resolution.Hosts.Should().ContainSingle().Which.Should().Be(new PluginConfigHost("MqttUrl", "broker.local", 1883));
    }

    [Theory]
    [InlineData("192.168.1.20:8899", "http://192.168.1.20:8899/onvif", true)]
    [InlineData("192.168.1.20:8899", "http://192.168.1.20:8900/onvif", false)]
    [InlineData("192.168.1.20", "http://192.168.1.20:8900/onvif", true)]
    [InlineData("192.168.1.20", "http://192.168.1.21/onvif", false)]
    [InlineData("camera.local", "http://other.camera.local/", false)]
    [InlineData("[fd00::20]:8080", "http://[fd00::20]:8080/", true)]
    [InlineData("[fd00::20]:8080", "http://[fd00:0::20]:8080/", true)]
    [InlineData("[fd00::20]:8080", "http://[fd00::21]:8080/", false)]
    [InlineData("::ffff:192.168.1.20", "http://192.168.1.20:8080/", true)]
    [InlineData("::ffff:192.168.1.20", "http://[::ffff:192.168.1.20]:8080/", true)]
    [InlineData("bücher.local", "http://bücher.local/", true)]
    [InlineData("bücher.local", "http://xn--bcher-kva.local/", true)]
    [InlineData("camera.local.", "http://camera.local/", true)]
    public void An_owner_typed_host_admits_exactly_its_host_and_port(string typed, string url, bool admitted)
    {
        var scope = ScopeOf(typed);
        var uri = new Uri(url);

        scope.Admits(uri.Host, uri.Port).Should().Be(admitted);
        scope.AdmitsLanThroughOwner(uri.Host, uri.Port).Should().Be(admitted);
    }

    [Theory]
    [InlineData("bücher.example", "https://bücher.example/", true)]
    [InlineData("bücher.example", "https://xn--bcher-kva.example/", true)]
    [InlineData("xn--bcher-kva.example", "https://bücher.example/", true)]
    [InlineData("*.bücher.example", "https://shop.bücher.example/", true)]
    [InlineData("**.bücher.example", "https://a.shop.xn--bcher-kva.example/", true)]
    [InlineData("api.example.com", "https://API.Example.com/", true)]
    [InlineData("api.example.com:8443", "https://api.example.com:8443/", true)]
    [InlineData("api.example.com:8443", "https://api.example.com/", false)]
    [InlineData("*.example.com", "https://example.com/", false)]
    [InlineData("camera.example.com.", "https://camera.example.com/", true)]
    [InlineData("Camera.Example.com:8443", "https://camera.example.com.:8443/", true)]
    [InlineData("bücher.example", "https://buecher.example/", false)]
    public void A_fixed_manifest_host_admits_its_host_however_the_request_spells_it(string pattern, string url, bool admitted)
    {
        var uri = new Uri(url);

        PluginEgressScope.FromGrant(PluginHostScope.FromTokens([pattern])).Admits(uri.Host, uri.Port).Should().Be(admitted);
    }

    [Theory]
    [InlineData("api.example.com:8443", "https://api.example.com:8443/", true)]
    [InlineData("api.example.com:8443", "https://api.example.com:9999/", false)]
    [InlineData("[fd00::20]:8443", "http://[fd00::20]:8443/", false)]
    [InlineData("[fd00::20]:8443", "http://[fd00::20]:9999/", false)]
    [InlineData("[::ffff:192.168.1.20]:443", "https://192.168.1.20:8080/", false)]
    [InlineData("::ffff:192.168.1.20", "http://192.168.1.20/", false)]
    [InlineData("::ffff:192.168.1.20", "http://[::ffff:192.168.1.20]/", false)]
    public void A_granted_address_pattern_is_never_widened_to_other_ports_or_spellings(string pattern, string url, bool admitted)
    {
        var uri = new Uri(url);

        PluginEgressScope.FromGrant(PluginHostScope.FromTokens([pattern])).Admits(uri.Host, uri.Port).Should().Be(admitted);
    }

    private static PluginEgressScope ScopeOf(string typed) =>
        PluginEgressScope.FromGrant(
            PluginHostScope.FromTokens(["config:OnvifHost:host"]),
            PluginConfigHosts.Resolve(["config:OnvifHost:host"], new Dictionary<string, string> { ["OnvifHost"] = typed }).Hosts);
}
