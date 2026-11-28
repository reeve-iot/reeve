namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>Lifecycle callbacks the client raises so an adapter can log session events without the client
/// taking an ILogger. All methods are best-effort and must not throw — the client does not guard them.</summary>
public interface IWorkloadSessionObserver
{
    /// <summary>The transport connected and the server accepted HELLO (HELLO_ACK received).</summary>
    void OnSessionEstablished() { }

    /// <summary>A full-state snapshot was pushed: after every (re)connect, and on a live session after a frame the
    /// full outbound buffer dropped was repaired. <see cref="OnSessionEstablished"/> alone marks a new session.</summary>
    void OnSnapshotSent(SnapshotPayload snapshot) { }

    /// <summary>The connect attempt itself failed (before any handshake).</summary>
    void OnConnectFailed(Exception exception) { }

    /// <summary>The established session faulted/ended and will be retried.</summary>
    void OnSessionFaulted(Exception exception) { }

    /// <summary>A reconnect was scheduled after <paramref name="delay"/> (attempt number is post-increment).</summary>
    void OnReconnectScheduled(int attempt, TimeSpan delay) { }

    /// <summary>The server sent a <c>reauth</c> frame (near-expiry re-present).</summary>
    void OnReauthRequested(string? reason) { }

    /// <summary>The server sent a CLOSE frame with an optional reason.</summary>
    void OnServerClose(string? reason) { }

    /// <summary>A frame arrived before the HELLO_ACK and did not fit the replay buffer, so it was dropped. A
    /// dropped COMMAND is never redelivered — its durable row is already Delivered — so this is a real loss.</summary>
    void OnPreHandshakeFrameDropped(SessionFrameType type, string? messageId) { }
}

/// <summary>A no-op <see cref="IWorkloadSessionObserver"/> for callers that do not need lifecycle hooks.</summary>
public sealed class NullWorkloadSessionObserver : IWorkloadSessionObserver
{
    public static readonly NullWorkloadSessionObserver Instance = new();
    private NullWorkloadSessionObserver() { }
}
