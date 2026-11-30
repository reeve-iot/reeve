using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Reeve.PluginAbstractions;

namespace Reeve.Api.Tests;

public sealed class WasmEndpointResponseHeaderTests
{
    private const string HostCsp = "default-src 'self'; script-src 'self'";

    [Fact]
    public async Task A_guest_cannot_set_a_cookie_or_replace_the_host_security_headers()
    {
        var context = ContextAfterSecurityHeaderMiddleware();
        var guest = new HttpEndpointResponse(
            200,
            new Dictionary<string, string>
            {
                ["Set-Cookie"] = "rv_session=attacker; Path=/",
                ["Content-Security-Policy"] = "script-src * 'unsafe-inline'",
                ["content-security-policy-report-only"] = "script-src *",
                ["X-Content-Type-Options"] = "sniff",
                ["X-Frame-Options"] = "ALLOWALL",
                ["Access-Control-Allow-Origin"] = "https://evil.example",
                ["Cross-Origin-Opener-Policy"] = "unsafe-none",
                ["Clear-Site-Data"] = "\"cookies\"",
            },
            "<script>fetch('/api/users')</script>");

        await new WasmEndpointPluginRouting.EndpointPluginResult(guest).ExecuteAsync(context);

        var headers = context.Response.Headers;
        headers.ContainsKey("Set-Cookie").Should().BeFalse();
        headers.ContainsKey("Content-Security-Policy-Report-Only").Should().BeFalse();
        headers.ContainsKey("Access-Control-Allow-Origin").Should().BeFalse();
        headers.ContainsKey("Cross-Origin-Opener-Policy").Should().BeFalse();
        headers.ContainsKey("Clear-Site-Data").Should().BeFalse();
        headers.XContentTypeOptions.ToString().Should().Be("nosniff");
        headers.XFrameOptions.ToString().Should().Be("DENY");
        headers.ContentSecurityPolicy.ToArray().Should().BeEquivalentTo(
            [HostCsp, WasmEndpointPluginRouting.EndpointContentSecurityPolicy],
            "the host policy stays and every guest document is additionally sandboxed, so its script never runs on the origin");
    }

    [Theory]
    [InlineData(302, "Location", "/api/auth/logout")]
    [InlineData(307, "Location", "/api/plugins/grants")]
    [InlineData(401, "WWW-Authenticate", "Basic realm=\"Reeve\"")]
    [InlineData(200, "Service-Worker-Allowed", "/")]
    [InlineData(200, "Alt-Svc", "h2=\"evil.example:443\"")]
    [InlineData(200, "Link", "</evil.css>; rel=stylesheet")]
    [InlineData(200, "Refresh", "0; url=https://evil.example")]
    [InlineData(200, "X-Accel-Redirect", "/internal/")]
    [InlineData(200, "X-Echo-Path", "ping")]
    public async Task A_header_outside_the_content_allowlist_never_reaches_the_client(int status, string name, string value)
    {
        var context = ContextAfterSecurityHeaderMiddleware();
        var guest = new HttpEndpointResponse(status, new Dictionary<string, string> { [name] = value }, null);

        await new WasmEndpointPluginRouting.EndpointPluginResult(guest).ExecuteAsync(context);

        context.Response.Headers.ContainsKey(name).Should().BeFalse();
    }

    [Fact]
    public async Task An_html_page_from_the_guest_is_served_sandboxed_with_its_content_headers()
    {
        var context = ContextAfterSecurityHeaderMiddleware();
        var guest = new HttpEndpointResponse(
            201,
            new Dictionary<string, string>
            {
                ["Content-Type"] = "text/html; charset=utf-8",
                ["Cache-Control"] = "no-store",
                ["ETag"] = "\"v1\"",
            },
            "<html><script>alert(1)</script></html>");

        await new WasmEndpointPluginRouting.EndpointPluginResult(guest).ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(201);
        context.Response.Headers.ContentType.ToString().Should().Be("text/html; charset=utf-8");
        context.Response.Headers.CacheControl.ToString().Should().Be("no-store");
        context.Response.Headers.ETag.ToString().Should().Be("\"v1\"");
        context.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
        context.Response.Headers.ContentSecurityPolicy.ToArray().Should().Contain(WasmEndpointPluginRouting.EndpointContentSecurityPolicy);
        context.Response.Body.Position = 0;
        new StreamReader(context.Response.Body).ReadToEnd().Should().Be("<html><script>alert(1)</script></html>");
    }

    private static DefaultHttpContext ContextAfterSecurityHeaderMiddleware()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
        context.Response.Headers.Append("X-Frame-Options", "DENY");
        context.Response.Headers.Append("Content-Security-Policy", HostCsp);
        return context;
    }
}
