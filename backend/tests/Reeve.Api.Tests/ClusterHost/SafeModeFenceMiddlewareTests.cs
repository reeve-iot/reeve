using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Reeve.Api.ClusterHost;
using Reeve.Application.Bootstrap;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class SafeModeFenceMiddlewareTests
{
    [Fact]
    public async Task An_unmarked_endpoint_is_refused_in_the_shape_of_a_fenced_member()
    {
        var context = Request(new Endpoint(null, new EndpointMetadataCollection(), "api/rooms"));
        var reached = false;

        await Middleware(true, () => reached = true).InvokeAsync(context);

        reached.Should().BeFalse("nothing runs on a refused request");
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        context.Response.Headers.RetryAfter.ToString().Should().Be("1");
        using var body = await JsonDocument.ParseAsync(Body(context));
        body.RootElement.GetProperty("errorCode").GetString().Should().Be("replica_not_serving");
        body.RootElement.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task A_websocket_upgrade_to_an_unmarked_endpoint_is_refused_before_it_is_accepted()
    {
        var context = Request(new Endpoint(null, new EndpointMetadataCollection(), "ws/workloads"));
        context.Request.Headers.Connection = "Upgrade";
        context.Request.Headers.Upgrade = "websocket";
        var reached = false;

        await Middleware(true, () => reached = true).InvokeAsync(context);

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task An_endpoint_marked_allow_when_fenced_passes()
    {
        var marked = new Endpoint(null, new EndpointMetadataCollection(new AllowWhenFencedAttribute()), "api/admin/recovery/status");
        var context = Request(marked);
        var reached = false;

        await Middleware(true, () => reached = true).InvokeAsync(context);

        reached.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task A_request_that_reaches_no_endpoint_is_refused_like_the_library_refuses_it()
    {
        var context = Request(null);
        var reached = false;

        await Middleware(true, () => reached = true).InvokeAsync(context);

        reached.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task Outside_safe_mode_every_request_passes()
    {
        var context = Request(new Endpoint(null, new EndpointMetadataCollection(), "api/rooms"));
        var reached = false;

        await Middleware(false, () => reached = true).InvokeAsync(context);

        reached.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    private static SafeModeFenceMiddleware Middleware(bool safeMode, Action reached) =>
        new(_ =>
        {
            reached();
            return Task.CompletedTask;
        }, new SafeModeState(safeMode, safeMode ? "test" : null));

    private static DefaultHttpContext Request(Endpoint? endpoint)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.SetEndpoint(endpoint);
        return context;
    }

    private static Stream Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return context.Response.Body;
    }
}
