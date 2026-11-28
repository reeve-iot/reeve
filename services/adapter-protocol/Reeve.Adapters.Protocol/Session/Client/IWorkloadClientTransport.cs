using System.Net.WebSockets;

namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>The duplex message pipe <see cref="WorkloadSessionClient"/> speaks over. One instance models one
/// connection attempt: each send/receive carries exactly one envelope, and a disconnect discards the transport.</summary>
public interface IWorkloadClientTransport : IAsyncDisposable
{
    /// <summary>Opens the connection, presenting the bearer credential in the <c>Authorization</c> header only,
    /// never the query string. Throws on failure so the caller's reconnect loop handles it.</summary>
    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>Sends one complete session frame (already serialized to UTF-8 wire bytes) as a single text message.</summary>
    Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken);

    /// <summary>Receives the next complete inbound message, reassembling fragments. Returns <c>null</c> when the
    /// peer closed the connection — the signal to reconnect.</summary>
    Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken);

    /// <summary>Best-effort orderly close; never throws (a peer that has already vanished is not an error).</summary>
    Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken);
}

/// <summary>Mints a fresh <see cref="IWorkloadClientTransport"/> per connection attempt, so production uses a
/// real socket while tests supply an in-memory pipe.</summary>
public interface IWorkloadClientTransportFactory
{
    /// <summary>Creates (but does not yet connect) a transport for the next attempt.</summary>
    IWorkloadClientTransport Create();
}
