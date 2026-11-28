namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>The adapter-side contract <see cref="WorkloadSessionClient"/> calls back into; the client owns
/// transport, HELLO, ack/de-dupe, heartbeat and backoff, and drives snapshot-on-reconnect itself.</summary>
public interface IWorkloadSessionOwner
{
    /// <summary>Builds the full current state pushed immediately after (re)connect + HELLO, and again on a live
    /// session once a frame the full outbound buffer dropped has to be repaired. MUST reflect live state at call
    /// time, not a cached handshake-time value, so either push resynchronises the backend.</summary>
    ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken);

    /// <summary>Handles an inbound Command. Do not throw for an unsupported command — return an unsuccessful
    /// <see cref="AdapterCommandResponse"/> with the correlation id, so the caller's wait always resolves.</summary>
    ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken);
}
