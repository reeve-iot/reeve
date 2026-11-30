using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Api.Authentication;
using Reeve.Contracts;

namespace Reeve.Api.Tests.Authentication;

public sealed class CrossSiteSessionRequestMiddlewareTests
{
    private const string AllowedOrigin = "https://dashboard.example.test";

    [Theory]
    [InlineData("POST", "same-site")]
    [InlineData("PUT", "cross-site")]
    [InlineData("DELETE", "same-site")]
    [InlineData("PATCH", "Same-Site")]
    public async Task A_state_changing_session_request_from_another_site_is_refused(string method, string fetchSite)
    {
        var context = SessionRequest(method, fetchSite, origin: "http://home.example.test:8123");

        var reached = await RunAsync(context);

        reached.Should().BeFalse("nothing may run on a request another site sent with the user's session");
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        using var body = await JsonDocument.ParseAsync(Body(context));
        body.RootElement.GetProperty("errorCode").GetString().Should().Be(CrossSiteSessionRequestMiddleware.ErrorCode);
    }

    [Fact]
    public async Task A_hub_websocket_upgrade_from_another_site_is_refused_before_it_is_accepted()
    {
        var context = SessionRequest("GET", "same-site", origin: "http://home.example.test:8123");
        context.Request.Path = "/hubs/devices";
        context.Request.Headers.Connection = "Upgrade";
        context.Request.Headers.Upgrade = "websocket";

        var reached = await RunAsync(context);

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task A_hub_websocket_upgrade_from_the_same_origin_passes()
    {
        var context = SessionRequest("GET", "same-origin", origin: "https://reeve.example.test");
        context.Request.Path = "/hubs/devices";
        context.Request.Headers.Connection = "Upgrade";
        context.Request.Headers.Upgrade = "websocket";

        (await RunAsync(context)).Should().BeTrue();
    }

    [Theory]
    [InlineData("same-origin")]
    [InlineData("none")]
    public async Task A_state_changing_session_request_the_browser_calls_same_origin_or_user_initiated_passes(string fetchSite)
    {
        var context = SessionRequest("POST", fetchSite, origin: "https://reeve.example.test");

        (await RunAsync(context)).Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Theory]
    [InlineData(AllowedOrigin)]
    [InlineData("https://DASHBOARD.example.test")]
    public async Task A_state_changing_session_request_from_an_allowed_origin_passes(string origin)
    {
        var context = SessionRequest("POST", "cross-site", origin);

        (await RunAsync(context)).Should().BeTrue();
    }

    [Fact]
    public async Task A_state_changing_session_request_without_fetch_metadata_passes()
    {
        var context = SessionRequest("POST", fetchSite: null, origin: null);

        (await RunAsync(context)).Should().BeTrue("a plain-HTTP browser and a non-browser client send no Sec-Fetch-Site");
    }

    [Fact]
    public async Task A_personal_access_token_request_from_another_site_passes()
    {
        var context = SessionRequest("POST", "cross-site", origin: "http://home.example.test:8123");
        context.Request.Headers.Authorization = $"Bearer {PatAuthenticationDefaults.TokenPrefix}abc";

        (await RunAsync(context)).Should().BeTrue("a bearer token is authenticated by its token, not by the cookie the browser attached");
    }

    [Fact]
    public async Task A_read_from_another_site_passes()
    {
        var context = SessionRequest("GET", "same-site", origin: "http://home.example.test:8123");

        (await RunAsync(context)).Should().BeTrue();
    }

    [Fact]
    public async Task A_state_changing_request_from_another_site_without_the_session_cookie_passes()
    {
        var context = SessionRequest("POST", "cross-site", origin: "http://home.example.test:8123");
        context.Request.Headers.Cookie = "other=1";

        (await RunAsync(context)).Should().BeTrue();
    }

    private static async Task<bool> RunAsync(HttpContext context)
    {
        var reached = false;
        var middleware = new CrossSiteSessionRequestMiddleware(
            _ =>
            {
                reached = true;
                return Task.CompletedTask;
            },
            [AllowedOrigin + "/"],
            NullLogger<CrossSiteSessionRequestMiddleware>.Instance);

        await middleware.InvokeAsync(context);
        return reached;
    }

    private static DefaultHttpContext SessionRequest(string method, string? fetchSite, string? origin)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Request.Method = method;
        context.Request.Path = "/api/rooms";
        context.Request.Headers.Cookie = $"{SessionCookieDefaults.CookieName}=session-id";
        if (fetchSite is not null)
        {
            context.Request.Headers["Sec-Fetch-Site"] = fetchSite;
        }

        if (origin is not null)
        {
            context.Request.Headers.Origin = origin;
        }

        return context;
    }

    private static Stream Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return context.Response.Body;
    }
}
