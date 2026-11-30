using AwesomeAssertions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class LanDiscoveryHelperTests
{
    private const string SonosResponse =
        "HTTP/1.1 200 OK\r\n" +
        "CACHE-CONTROL: max-age = 1800\r\n" +
        "LOCATION: http://192.168.1.50:1400/xml/device_description.xml\r\n" +
        "ST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n" +
        "USN: uuid:RINCON_ABC123::urn:schemas-upnp-org:device:ZonePlayer:1\r\n" +
        "SERVER: Linux UPnP/1.0 Sonos/70.3\r\n\r\n";

    [Fact]
    public void Parses_location_st_usn_server_and_address()
    {
        var device = LanDiscoveryHelper.ParseSsdpResponse(SonosResponse, "192.168.1.50");

        device.Should().NotBeNull();
        device!.Location.Should().Be("http://192.168.1.50:1400/xml/device_description.xml");
        device.SearchTarget.Should().Be("urn:schemas-upnp-org:device:ZonePlayer:1");
        device.UniqueServiceName.Should().Be("uuid:RINCON_ABC123::urn:schemas-upnp-org:device:ZonePlayer:1");
        device.Server.Should().Be("Linux UPnP/1.0 Sonos/70.3");
        device.Address.Should().Be("192.168.1.50");
    }

    [Fact]
    public void Header_names_are_case_insensitive()
    {
        var resp = "HTTP/1.1 200 OK\r\nlocation: http://10.0.0.9:8060/\r\nst: roku:ecp\r\n\r\n";

        var device = LanDiscoveryHelper.ParseSsdpResponse(resp, "10.0.0.9");

        device.Should().NotBeNull();
        device!.Location.Should().Be("http://10.0.0.9:8060/");
        device.SearchTarget.Should().Be("roku:ecp");
    }

    [Fact]
    public void Captures_all_headers_and_leaves_absent_optionals_null()
    {
        var resp = "HTTP/1.1 200 OK\r\nLOCATION: http://host/desc.xml\r\nEXT:\r\n\r\n";

        var device = LanDiscoveryHelper.ParseSsdpResponse(resp, "host");

        device.Should().NotBeNull();
        device!.Location.Should().Be("http://host/desc.xml");
        device.SearchTarget.Should().BeNull("no ST header was present");
        device.Server.Should().BeNull();
        device.Headers.Should().ContainKey("EXT");
        device.Headers.Keys.Should().Contain("LOCATION");
    }

    [Fact]
    public void Returns_null_for_a_response_without_headers()
    {
        LanDiscoveryHelper.ParseSsdpResponse("HTTP/1.1 200 OK\r\n\r\n", "host").Should().BeNull();
        LanDiscoveryHelper.ParseSsdpResponse("", "host").Should().BeNull();
    }
}
