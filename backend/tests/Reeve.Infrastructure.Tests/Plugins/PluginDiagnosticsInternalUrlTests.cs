using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDiagnosticsInternalUrlTests
{
    [Theory]
    [InlineData("http://bridge/status")]
    [InlineData("https://localhost:8443/x")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://10.0.0.5")]
    [InlineData("http://172.16.0.1")]
    [InlineData("http://172.31.255.255")]
    [InlineData("http://192.168.1.20/api")]
    [InlineData("http://169.254.10.10")]
    public void A_url_inside_the_local_network_is_internal(string url)
    {
        PluginDiagnosticsService.IsInternalUrl(url).Should().BeTrue();
    }

    [Theory]
    [InlineData("http://172.15.0.1")]
    [InlineData("http://172.32.0.1")]
    [InlineData("http://11.0.0.1")]
    [InlineData("http://192.169.1.1")]
    [InlineData("http://8.8.8.8")]
    [InlineData("https://example.com/path")]
    [InlineData("ftp://10.0.0.5/file")]
    [InlineData("not a url")]
    [InlineData("")]
    [InlineData(null)]
    public void A_public_or_non_http_value_is_not_internal(string? value)
    {
        PluginDiagnosticsService.IsInternalUrl(value).Should().BeFalse();
    }

    [Fact]
    public void Redacting_a_scalar_node_leaves_it_untouched()
    {
        var scalar = JsonValue.Create("plain")!;

        PluginDiagnosticsService.RedactInPlace(scalar, new HashSet<string> { "plain" });

        scalar.GetValue<string>().Should().Be("plain");
    }
}
