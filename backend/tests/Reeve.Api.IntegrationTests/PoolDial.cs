using System.Net.WebSockets;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Handshake;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Api.IntegrationTests;

internal static class PoolDial
{
    internal static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    internal static string NewPoolId() => $"pool-{Guid.NewGuid():N}"[..20];

    internal static Task<WebSocket> ConnectAsync(WebApplicationFactory<Program> host, string poolId, string? bearer) =>
        ConnectAsync(host.Server, poolId, bearer);

    internal static async Task<WebSocket> ConnectAsync(TestServer server, string poolId, string? bearer)
    {
        var client = server.CreateWebSocketClient();
        if (bearer is not null)
        {
            client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {bearer}";
        }

        var baseAddress = server.BaseAddress;
        var builder = new UriBuilder(baseAddress)
        {
            Scheme = baseAddress.Scheme == "https" ? "wss" : "ws",
            Path = $"{PoolGatewayRoute.Prefix}{poolId}",
        };
        return await client.ConnectAsync(builder.Uri, CancellationToken.None).WaitAsync(HangGuard);
    }

    internal static async Task<string> FailureOfAsync(WebApplicationFactory<Program> host, string poolId, string? bearer)
    {
        try
        {
            using var socket = await ConnectAsync(host, poolId, bearer);
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }

        return "the dial was accepted";
    }

    internal static async Task<AcceptedDial> DialAsync(
        WebApplicationFactory<Program> host, string poolId, string bearer, Guid? replicaId = null)
    {
        var socket = await ConnectAsync(host, poolId, bearer);
        var stream = WebSocketStream.Create(socket, WebSocketMessageType.Binary, PoolDeadlines.SocketClose);
        try
        {
            var hello = new PoolHello(PoolBuild.Current, poolId, replicaId ?? Guid.NewGuid(), 4242);
            var ack = await PoolHandshake.SendHelloAsync(stream, stream, hello, TimeProvider.System, CancellationToken.None).WaitAsync(HangGuard);
            return new AcceptedDial(socket, stream, ack);
        }
        catch
        {
            await stream.DisposeAsync();
            socket.Dispose();
            throw;
        }
    }

    internal sealed class AcceptedDial(WebSocket socket, Stream stream, PoolHelloAck ack) : IAsyncDisposable
    {
        internal Stream Stream { get; } = stream;

        internal PoolHelloAck Ack { get; } = ack;

        public async ValueTask DisposeAsync()
        {
            await Stream.DisposeAsync();
            socket.Dispose();
        }
    }
}
