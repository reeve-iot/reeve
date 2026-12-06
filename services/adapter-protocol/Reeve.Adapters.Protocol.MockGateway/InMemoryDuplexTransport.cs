using System.Net.WebSockets;
using System.Threading.Channels;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.Protocol.MockGateway;

/// <summary>An in-process duplex pipe standing in for a socket. Closing either endpoint surfaces as a
/// <c>null</c> receive on the other, so reconnect logic is exercised without timing flakiness.</summary>
public sealed class InMemoryDuplexTransport
{
    private readonly Channel<byte[]> clientToServer = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> serverToClient = Channel.CreateUnbounded<byte[]>();

    /// <summary>The endpoint handed to the client under test (implements <see cref="IWorkloadClientTransport"/>).</summary>
    public IWorkloadClientTransport ClientEndpoint { get; }

    internal IServerChannel ServerEndpoint { get; }

    public InMemoryDuplexTransport()
    {
        ClientEndpoint = new ClientSide(this);
        ServerEndpoint = new ServerSide(this);
    }

    /// <summary>Abruptly severs the pipe (both directions) — the mock-induced disconnect that triggers a client reconnect.</summary>
    public void Disconnect()
    {
        clientToServer.Writer.TryComplete();
        serverToClient.Writer.TryComplete();
    }

    private sealed class ClientSide(InMemoryDuplexTransport pipe) : IWorkloadClientTransport
    {
        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            pipe.clientToServer.Writer.TryWrite(utf8Frame.ToArray());
            return Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (await pipe.serverToClient.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) &&
                    pipe.serverToClient.Reader.TryRead(out var frame))
                {
                    return frame;
                }
            }
            catch (ChannelClosedException)
            {
            }

            return null;
        }

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken)
        {
            pipe.Disconnect();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            pipe.Disconnect();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ServerSide(InMemoryDuplexTransport pipe) : IServerChannel
    {
        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            pipe.serverToClient.Writer.TryWrite(utf8Frame.ToArray());
            return Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (await pipe.clientToServer.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false) &&
                    pipe.clientToServer.Reader.TryRead(out var frame))
                {
                    return frame;
                }
            }
            catch (ChannelClosedException)
            {
            }

            return null;
        }

        public Task ForceCloseAsync()
        {
            pipe.Disconnect();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            pipe.Disconnect();
            return ValueTask.CompletedTask;
        }
    }
}
