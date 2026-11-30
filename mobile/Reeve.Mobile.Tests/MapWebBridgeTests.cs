using AwesomeAssertions;
using Reeve.Mobile.Core.Devices;
using Xunit;

namespace Reeve.Mobile.Tests;

public sealed class MapWebBridgeTests
{
    private static readonly MapFrame Frame = new(55.09, 18.07, 150, [
        new MapFramePerson("80e29995-64c4-4fe1-b954-784b262c663a", "u1", "A", "Alex", "Pixel 8", 55.111, 18.111, true)]);

    [Fact]
    public void Builds_a_single_line_script_call()
    {
        var script = MapWebBridge.BuildSetFrameScript(Frame);

        script.Should().StartWith("setFrameB64('").And.EndWith("')");
        script.Should().NotContain("\n");
    }

    [Fact]
    public void Builds_a_theme_script_for_each_theme()
    {
        MapWebBridge.BuildSetThemeScript(isDark: true).Should().Be("setTheme('dark')");
        MapWebBridge.BuildSetThemeScript(isDark: false).Should().Be("setTheme('light')");
    }

    [Theory]
    [InlineData("reeve-map://person/80e29995-64c4-4fe1-b954-784b262c663a", "80e29995-64c4-4fe1-b954-784b262c663a")]
    [InlineData("reeve-map://person/80e29995-64c4-4fe1-b954-784b262c663a?ignored=1", "80e29995-64c4-4fe1-b954-784b262c663a")]
    [InlineData("reeve-map://person/80e29995-64c4-4fe1-b954-784b262c663a%3APhone%3Ainstall-a",
        "80e29995-64c4-4fe1-b954-784b262c663a:Phone:install-a")]
    public void Recognises_a_device_tap(string url, string expectedDeviceId)
    {
        MapWebBridge.TryReadDeviceTap(url, out var deviceId).Should().BeTrue();
        deviceId.Should().Be(expectedDeviceId);
    }

    [Theory]
    [InlineData("https://tile.openstreetmap.org/10/1/1.png")]
    [InlineData("file:///android_asset/map/index.html")]
    [InlineData("reeve-map://person/")]
    [InlineData("reeve-map://something-else/1")]
    [InlineData("")]
    [InlineData(null)]
    public void Ignores_anything_that_is_not_a_device_tap(string? url)
    {
        MapWebBridge.TryReadDeviceTap(url, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("file:///android_asset/map/index.html", MapNavigationDecision.Allow)]
    [InlineData("file:///android_asset/map/index.html#x", MapNavigationDecision.Allow)]
    [InlineData("https://www.openstreetmap.org/copyright", MapNavigationDecision.OpenExternally)]
    [InlineData("http://leafletjs.com", MapNavigationDecision.OpenExternally)]
    [InlineData("javascript:alert(1)", MapNavigationDecision.Block)]
    [InlineData("data:text/html,hi", MapNavigationDecision.Block)]
    [InlineData("file:///data/data/app/secret.html", MapNavigationDecision.Block)]
    [InlineData("file:///android_asset/map/../other.html", MapNavigationDecision.Block)]
    [InlineData("", MapNavigationDecision.Block)]
    [InlineData(null, MapNavigationDecision.Block)]
    public void Decides_where_a_map_navigation_goes(string? url, MapNavigationDecision expected)
    {
        MapWebBridge.DecideNavigation(url).Should().Be(expected);
    }

    [Fact]
    public void Treats_only_the_bundled_map_page_as_local()
    {
        MapWebBridge.IsLocalPage(MapWebBridge.LocalPageUrl).Should().BeTrue();
        MapWebBridge.IsLocalPage("https://www.openstreetmap.org/").Should().BeFalse();
    }
}
