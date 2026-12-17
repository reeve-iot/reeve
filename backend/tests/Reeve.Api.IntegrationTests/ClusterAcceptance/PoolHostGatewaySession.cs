using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Api.IntegrationTests.ClusterHost;
using Reeve.Application.Workloads;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal sealed class PoolHostGatewaySession : IDisposable
{
    private readonly WebSocket socket;

    private PoolHostGatewaySession(WebSocket socket) => this.socket = socket;

    public static async Task<PoolHostGatewaySession> ConnectAsync(FencedReplica at, Guid workloadInstanceId, TimeSpan bound)
    {
        string token;
        await using (var scope = at.Services.CreateAsyncScope())
        {
            token = (await scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>().MintAsync(workloadInstanceId)).RawToken;
        }

        using var cancellation = new CancellationTokenSource(bound);
        var client = at.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {token}";
        var address = new UriBuilder(at.Server.BaseAddress) { Scheme = "ws", Path = $"/ws/workloads/{workloadInstanceId}" };
        var session = new PoolHostGatewaySession(await client.ConnectAsync(address.Uri, cancellation.Token));
        try
        {
            var hello = new HelloFrame(workloadInstanceId.ToString(), "1.0.0", "spec-hash", new ProtocolRange("1", "1"));
            await session.SendAsync(SessionProtocol.CreateHello(hello), bound);
            await session.ReadUntilAsync(text => SessionProtocol.Parse(Encoding.UTF8.GetBytes(text)) is { IsSuccess: true, Envelope.Type: SessionFrameType.HelloAck }, bound);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public Task SendSnapshotAsync(IReadOnlyList<DiscoveredDeviceMessage> devices, IReadOnlyList<DeviceStateMessage> states, TimeSpan bound) =>
        SendAsync(SessionProtocol.CreateSnapshot(new SnapshotPayload(devices, states)), bound);

    public Task SendStateAsync(DeviceStateMessage state, TimeSpan bound) => SendAsync(SessionProtocol.CreateData(state, SessionDataKinds.State), bound);

    public Task SendDiscoveredAsync(DiscoveredDeviceMessage discovered, TimeSpan bound) => SendAsync(SessionProtocol.CreateData(discovered, SessionDataKinds.Discovered), bound);

    public Task SendDataAsync(string dataKind, string payloadJson, TimeSpan bound) =>
        SendAsync(SessionProtocol.CreateData(JsonDocument.Parse(payloadJson).RootElement.Clone(), dataKind), bound);

    public Task WaitForCloseFrameAsync(string reasonText, TimeSpan bound) =>
        ReadUntilAsync(text => text.Contains(reasonText, StringComparison.Ordinal), bound);

    public async Task<IReadOnlyList<string>> WaitUntilClosedAsync(TimeSpan bound, CancellationToken stop = default)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cancellation.CancelAfter(bound);
        var closeFrames = new List<string>();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer, cancellation.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    return closeFrames;
                }

                message.Write(buffer, 0, received.Count);
            }
            while (!received.EndOfMessage);

            var text = Encoding.UTF8.GetString(message.ToArray());
            if (IsCloseFrame(text))
            {
                closeFrames.Add(text);
            }
        }
    }

    public void Dispose() => socket.Dispose();

    private async Task SendAsync(SessionEnvelope envelope, TimeSpan bound)
    {
        using var cancellation = new CancellationTokenSource(bound);
        await socket.SendAsync(Encoding.UTF8.GetBytes(SessionProtocol.Serialize(envelope)).AsMemory(), WebSocketMessageType.Text, true, cancellation.Token);
    }

    private async Task ReadUntilAsync(Func<string, bool> wanted, TimeSpan bound)
    {
        using var cancellation = new CancellationTokenSource(bound);
        var closeFrames = new List<string>();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer, cancellation.Token);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    throw new InvalidOperationException(
                        $"The gateway socket was closed ({received.CloseStatus}: {received.CloseStatusDescription}) before the frame the fact waits for; "
                        + $"the close frames read before it: [{string.Join(" | ", closeFrames)}].");
                }

                message.Write(buffer, 0, received.Count);
            }
            while (!received.EndOfMessage);

            var text = Encoding.UTF8.GetString(message.ToArray());
            if (wanted(text))
            {
                return;
            }

            if (IsCloseFrame(text))
            {
                closeFrames.Add(text);
            }
        }
    }

    private static bool IsCloseFrame(string text) =>
        SessionProtocol.Parse(Encoding.UTF8.GetBytes(text)) is { IsSuccess: true, Envelope.Type: SessionFrameType.Close };
}
