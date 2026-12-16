using Reeve.Application.Cameras.MediaPlane;
using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Configuration;
using Reeve.PluginAbstractions.Cameras;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.MediaPlane;

public class MediaPlaneViewerIceServersTests
{
    private static MediaPlaneSettings Configured(params string[] urls) => new()
    {
        ControlAddress = new Uri("http://plane.test:9997"),
        SignallingAddress = new Uri("http://plane.test:8889"),
        Username = "viewer",
        ViewerStunUrls = urls.ToList(),
    };

    [Fact]
    public async Task Valid_viewer_servers_are_only_returned_for_a_configured_plane_session()
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(Configured("stun:stun.example.test:3478")));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IceServers.Should().ContainSingle().Which.Urls.Should().ContainSingle();
    }

    [Fact]
    public async Task Invalid_or_unconfigured_urls_leave_viewer_ice_off()
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(Configured("https://wrong.test")));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IceServers.Should().BeEmpty();
    }

    [Fact]
    public async Task An_invalid_stun_url_is_dropped_on_its_own_and_the_valid_ones_are_still_served()
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(
            Configured("stun:stun.example.test:3478", "https://invalid.test", "stun:192.0.2.1")));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IceServers.Should().ContainSingle().Which.Urls.Should().Equal("stun:stun.example.test:3478", "stun:192.0.2.1");
    }

    [Fact]
    public async Task Only_invalid_stun_urls_leave_viewer_ice_off()
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(Configured("https://invalid.test")));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IsConfigured.Should().BeFalse();
    }

    [Theory]
    [InlineData("stuns:stun.example.test:5349")]
    [InlineData("stun://stun.example.test:3478")]
    [InlineData("stun:user@stun.example.test:3478")]
    [InlineData("stun:user:secret@stun.example.test:3478")]
    [InlineData("stun:stun.example.test:3478/path")]
    [InlineData("stun:stun.example.test:3478?transport=udp")]
    [InlineData("stun:stun.example.test:99999")]
    [InlineData("turn:stun.example.test:3478")]
    [InlineData("STUN:stun.example.test:3478 ")]
    [InlineData("stun:")]
    public async Task A_url_that_is_more_than_a_plain_stun_host_gives_the_browser_nothing(string url)
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(Configured(url)));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IceServers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("stun:stun.example.test")]
    [InlineData("stun:192.0.2.1:3478")]
    [InlineData("stun:[2001:db8::1]:3478")]
    public async Task A_plain_stun_host_with_or_without_a_port_is_handed_to_the_browser(string url)
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(Configured(url)));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IceServers.Should().ContainSingle().Which.Urls.Should().Equal(url);
    }

    [Fact]
    public async Task A_camera_direct_session_never_gets_viewer_servers()
    {
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(Configured("stun:stun.example.test:3478")));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), false);

        result.IceServers.Should().BeEmpty();
    }

    [Fact]
    public async Task Viewer_servers_stay_off_when_the_plane_is_not_configured()
    {
        var options = new MediaPlaneSettings
        {
            ViewerStunUrls = ["stun:stun.example.test:3478"],
        };
        var service = new MediaPlaneViewerIceServers(FixedMediaPlaneSettings.Of(options));

        var result = await service.ForSessionAsync(Guid.NewGuid(), Guid.NewGuid(), true);

        result.IceServers.Should().BeEmpty();
    }
}
