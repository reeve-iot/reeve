using System.Net.WebSockets;

namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>The production transport: a real <see cref="ClientWebSocket"/> to the workload gateway, presenting
/// the token in the Authorization header only. One instance per connection attempt.</summary>
public sealed class ClientWebSocketTransport : IWorkloadClientTransport
{
    private const int MaxInboundMessageBytes = 1024 * 1024;
    private const int ReceiveChunkBytes = 8192;

    private readonly Uri gatewayUri;
    private readonly string bearerToken;
    private readonly ClientWebSocket socket;

    public ClientWebSocketTransport(Uri gatewayUri, string bearerToken)
    {
        this.gatewayUri = gatewayUri ?? throw new ArgumentNullException(nameof(gatewayUri));
        this.bearerToken = bearerToken ?? throw new ArgumentNullException(nameof(bearerToken));
        socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");
    }

    public Task ConnectAsync(CancellationToken cancellationToken) => socket.ConnectAsync(gatewayUri, cancellationToken);

    public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken) =>
        socket.SendAsync(utf8Frame, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).AsTask();

    public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[ReceiveChunkBytes];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            try
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxInboundMessageBytes)
            {
                return null;
            }
        }
        while (!result.EndOfMessage);

        return message.ToArray();
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken)
    {
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                var truncated = reason.Length > 120 ? reason[..120] : reason;
                await socket.CloseAsync(status, truncated, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Hands out a fresh transport per connection attempt with the bearer token <b>re-read on every
/// <see cref="Create"/></b>, so a reconnect after reauth presents a rotated token rather than a captured one.</summary>
public sealed class ClientWebSocketTransportFactory : IWorkloadClientTransportFactory
{
    private readonly Uri gatewayUri;
    private readonly Func<string> tokenProvider;

    /// <summary>Fixed-token overload (the token never changes for this factory's lifetime).</summary>
    public ClientWebSocketTransportFactory(Uri gatewayUri, string bearerToken)
        : this(gatewayUri, TokenProviderFor(bearerToken))
    {
    }

    /// <summary>Token-provider overload: <paramref name="tokenProvider"/> is invoked on every
    /// <see cref="Create"/> so a reconnect picks up a freshly-read credential.</summary>
    public ClientWebSocketTransportFactory(Uri gatewayUri, Func<string> tokenProvider)
    {
        this.gatewayUri = gatewayUri ?? throw new ArgumentNullException(nameof(gatewayUri));
        this.tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
    }

    public IWorkloadClientTransport Create()
    {
        var token = tokenProvider() ?? throw new InvalidOperationException("Workload token provider returned null.");
        return new ClientWebSocketTransport(gatewayUri, token);
    }

    private static Func<string> TokenProviderFor(string bearerToken)
    {
        ArgumentNullException.ThrowIfNull(bearerToken);
        return () => bearerToken;
    }
}
