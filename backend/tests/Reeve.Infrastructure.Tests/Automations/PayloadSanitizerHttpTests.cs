using System.Collections.Generic;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Xunit;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class PayloadSanitizerHttpTests
{
    private static JsonNode Parse(string? json) { json.Should().NotBeNull(); return JsonNode.Parse(json!)!; }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("X-Api-Key")]
    public void SanitizeHttp_masks_sensitive_header_by_name(string headerName)
    {
        var headers = new[] { new KeyValuePair<string, string>(headerName, "super-secret-value") };
        var result = Parse(PayloadSanitizer.SanitizeHttp("https://example.com/x", headers, body: null, 1000));
        result["headers"]![headerName]!.GetValue<string>().Should().Be("***");
        result.ToJsonString().Should().NotContain("super-secret-value");
    }

    [Fact]
    public void SanitizeHttp_passes_non_sensitive_header_through()
    {
        var headers = new[] { new KeyValuePair<string, string>("Content-Type", "application/json") };
        Parse(PayloadSanitizer.SanitizeHttp("https://example.com", headers, null, 1000))
            ["headers"]!["Content-Type"]!.GetValue<string>().Should().Be("application/json");
    }

    [Fact]
    public void SanitizeHttp_strips_url_query_string()
    {
        var url = Parse(PayloadSanitizer.SanitizeHttp(
            "https://api.example.com/data?api_key=leak-me&page=2#frag", null, null, 1000))["url"]!.GetValue<string>();
        url.Should().Be("https://api.example.com/data");
        url.Should().NotContain("leak-me").And.NotContain("api_key").And.NotContain("frag");
    }

    [Fact]
    public void SanitizeHttp_masks_nested_secret_at_any_depth()
    {
        var result = Parse(PayloadSanitizer.SanitizeHttp("https://example.com", null,
            "{\"outer\":{\"inner\":{\"access_token\":\"nested-leak\",\"ok\":\"keep\"}}}", 1000));
        var inner = result["body"]!["outer"]!["inner"]!;
        inner["access_token"]!.GetValue<string>().Should().Be("***");
        inner["ok"]!.GetValue<string>().Should().Be("keep");
        result.ToJsonString().Should().NotContain("nested-leak");
    }

    [Fact]
    public void SanitizeHttp_masks_secret_inside_array_element()
    {
        var result = Parse(PayloadSanitizer.SanitizeHttp("https://example.com", null,
            "{\"items\":[{\"password\":\"arr-leak\"},{\"name\":\"fine\"}]}", 1000));
        result["body"]!["items"]![0]!["password"]!.GetValue<string>().Should().Be("***");
        result["body"]!["items"]![1]!["name"]!.GetValue<string>().Should().Be("fine");
    }

    [Fact]
    public void SanitizeHttp_keeps_non_json_body_as_capped_text()
        => Parse(PayloadSanitizer.SanitizeHttp("https://example.com", null, "plain text not json", 1000))
            ["body"]!.GetValue<string>().Should().Be("plain text not json");

    [Fact]
    public void SanitizeHttp_returns_null_when_everything_null()
        => PayloadSanitizer.SanitizeHttp(null, null, null, 1000).Should().BeNull();
}
