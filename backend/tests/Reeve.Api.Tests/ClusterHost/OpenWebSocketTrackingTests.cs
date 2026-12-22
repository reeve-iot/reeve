using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Reeve.Api.ClusterHost;
using Reeve.Cluster.AspNetCore;

namespace Reeve.Api.Tests.ClusterHost;

public sealed class OpenWebSocketTrackingTests
{
    [Fact]
    public async Task A_web_socket_is_aborted_with_the_open_connections_until_its_request_ends()
    {
        var connections = new ClusterConnections();
        var context = Request(isWebSocket: true, out var aborted);

        await new OpenWebSocketTracking(_ =>
        {
            connections.Count.Should().Be(1);
            connections.AbortAll();
            return Task.CompletedTask;
        }, connections).InvokeAsync(context);

        aborted.IsCancellationRequested.Should().BeTrue();
        await new OpenWebSocketTracking(_ => Task.CompletedTask, connections).InvokeAsync(Request(isWebSocket: true, out var ended));
        connections.AbortAll().Should().Be(0);
        ended.IsCancellationRequested.Should().BeFalse("a request that ended is no longer an open connection");
    }

    [Fact]
    public async Task An_ordinary_request_is_not_aborted_with_the_open_connections()
    {
        var connections = new ClusterConnections();
        var context = Request(isWebSocket: false, out var aborted);

        await new OpenWebSocketTracking(_ =>
        {
            connections.AbortAll();
            return Task.CompletedTask;
        }, connections).InvokeAsync(context);

        aborted.IsCancellationRequested.Should().BeFalse();
    }

    private static DefaultHttpContext Request(bool isWebSocket, out CancellationTokenSource aborted)
    {
        aborted = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(new Lifetime(aborted));
        context.Features.Set<IHttpWebSocketFeature>(new Upgrade(isWebSocket));
        return context;
    }

    private sealed class Lifetime(CancellationTokenSource aborted) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get => aborted.Token; set { } }

        public void Abort() => aborted.Cancel();
    }

    private sealed class Upgrade(bool isWebSocket) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => isWebSocket;

        public Task<System.Net.WebSockets.WebSocket> AcceptAsync(WebSocketAcceptContext context) => throw new NotSupportedException();
    }
}
