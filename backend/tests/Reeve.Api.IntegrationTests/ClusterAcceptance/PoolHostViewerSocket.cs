using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Reeve.Api.IntegrationTests.ClusterHost;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class PoolHostViewerSocket : IDisposable
{
    private readonly WebSocket socket;

    private PoolHostViewerSocket(WebSocket socket) => this.socket = socket;

    public static async Task<PoolHostViewerSocket> ConnectAsync(FencedReplica at, Guid deviceId, TimeSpan bound)
    {
        using var cancellation = new CancellationTokenSource(bound);
        var client = at.Server.CreateWebSocketClient();
        var socket = await client.ConnectAsync(new Uri(at.Server.BaseAddress, $"api/devices/{deviceId}/camera/webrtc.ws"), cancellation.Token);
        return new PoolHostViewerSocket(socket);
    }

    public async Task<JsonElement> ReadAsync(TimeSpan bound)
    {
        using var cancellation = new CancellationTokenSource(bound);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, cancellation.Token);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                throw new InvalidOperationException("The signalling socket was closed before the message the fact waits for.");
            }

            var message = JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, received.Count)).RootElement.Clone();
            if (message.GetProperty("type").GetString() != "keepalive")
            {
                return message;
            }
        }
    }

    public Task SendAsync(string message, TimeSpan bound)
    {
        using var cancellation = new CancellationTokenSource(bound);
        return socket.SendAsync(Encoding.UTF8.GetBytes(message).AsMemory(), WebSocketMessageType.Text, true, cancellation.Token).AsTask();
    }

    public void Dispose() => socket.Dispose();
}
