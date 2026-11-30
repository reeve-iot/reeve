using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Reeve.Api.Tests;

public sealed class WasmEndpointCredentialHeaderStrippingTests
{
    [Fact]
    public void BuildForwardedHeaders_strips_credential_headers_but_keeps_allow_listed_ones()
    {
        var inbound = new HeaderDictionary
        {
            ["Authorization"] = "Bearer pat_super_secret_token",
            ["Cookie"] = "rv_session=live-session-id",
            ["Proxy-Authorization"] = "Basic c2VjcmV0",
            ["Accept"] = "application/json",
            ["Content-Type"] = "application/json",
            ["User-Agent"] = "curl/8",
            ["X-Internal-Trace"] = "should-not-pass",
        };

        var forwarded = WasmEndpointPluginRouting.BuildForwardedHeaders(inbound);

        forwarded.Should().NotContainKey("Authorization");
        forwarded.Should().NotContainKey("Cookie");
        forwarded.Should().NotContainKey("Proxy-Authorization");
        forwarded.Should().NotContainKey("X-Internal-Trace");
        forwarded.Values.Should().NotContain(v => v.Contains("pat_super_secret_token"));
        forwarded.Values.Should().NotContain(v => v.Contains("live-session-id"));

        forwarded.Should().ContainKey("Accept");
        forwarded.Should().ContainKey("Content-Type");
        forwarded.Should().ContainKey("User-Agent");
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("AUTHORIZATION")]
    [InlineData("cookie")]
    [InlineData("PROXY-AUTHORIZATION")]
    public void BuildForwardedHeaders_strips_credential_headers_case_insensitively(string headerName)
    {
        var inbound = new HeaderDictionary { [headerName] = new StringValues("secret") };

        var forwarded = WasmEndpointPluginRouting.BuildForwardedHeaders(inbound);

        forwarded.Should().BeEmpty("a credential header must be dropped regardless of case");
    }
}
