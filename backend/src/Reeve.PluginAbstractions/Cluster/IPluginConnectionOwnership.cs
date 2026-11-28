using Reeve.Contracts.Devices.Canonical;

namespace Reeve.PluginAbstractions.Cluster;

/// <summary>Lets a plugin claim EXCLUSIVE ownership of a long-lived connection to one resource across replicas.
/// Acquire before opening, watch the lease to self-fence, and dispose it when the connection closes.</summary>
public interface IPluginConnectionOwnership
{
    /// <summary>True when acquisition goes through the cluster. The host answers true at every replica count.</summary>
    bool IsMultiReplica { get; }

    /// <summary>A held lease, or <c>null</c> for "not now", never "never": a peer owns it, or this replica is not serving. A thrown
    /// exception is transient too; open nothing, and retry on a bounded interval, also after <c>Lost</c> or an eviction.</summary>
    Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default);

    /// <summary>Runs this instance's own typed <see cref="IInputPlugin.SendDeviceCommandAsync(string, DeviceCommand, CancellationToken)"/>
    /// on the replica that holds the lease on <paramref name="resourceId"/>, and returns when it returned there. Call it from a
    /// replica that does not hold the lease; on the holder the call runs here without a hop. The host carries the call; the plugin
    /// type and instance are this plugin's own, so a plugin reaches only its own instance's leases.</summary>
    /// <remarks>
    /// <para>When this replica holds the lease, the plugin's own method runs here and its own exception comes back unchanged,
    /// which can be any exception, a <see cref="NotSupportedException"/> included. The holder exceptions below describe a
    /// call carried to another replica.</para>
    /// <para>A call that the holder runs is marked as forwarded on its async flow: calling any holder member from that flow
    /// throws <see cref="PluginHolderUnavailableException"/> with <see cref="PluginHolderUnavailableReason.AlreadyForwarded"/>,
    /// so a call is refused when it reaches the facility again on the same async flow. Work the plugin starts on that flow
    /// (a task, a timer, a cancellation callback) inherits the mark; work handed to a loop that was already running does not.
    /// When the plugin's own method calls a holder member after it already acted, that refusal does not mean nothing ran.</para>
    /// <para>The call fails fast and never waits for a new holder.</para>
    /// </remarks>
    /// <exception cref="PluginHolderUnavailableException">The call did not run anywhere; it is safe to retry.</exception>
    /// <exception cref="PluginHolderCallUnconfirmedException">The call may have run on the holder; retry only an idempotent command.</exception>
    /// <exception cref="PluginHolderCallFailedException">The holder answered with a failure.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; the call may have run.</exception>
    /// <exception cref="NotSupportedException">The host does not carry calls to the holder.</exception>
    Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not carry device commands to the connection holder.");

    /// <summary>Runs this instance's own raw
    /// <see cref="IInputPlugin.SendDeviceCommandAsync(string, string, string, CancellationToken)"/> on the replica that holds
    /// the lease on <paramref name="resourceId"/>, as the typed overload does; its remarks apply.</summary>
    /// <exception cref="PluginHolderUnavailableException">The call did not run anywhere; it is safe to retry.</exception>
    /// <exception cref="PluginHolderCallUnconfirmedException">The call may have run on the holder; retry only an idempotent command.</exception>
    /// <exception cref="PluginHolderCallFailedException">The holder answered with a failure.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; the call may have run.</exception>
    /// <exception cref="NotSupportedException">The host does not carry calls to the holder.</exception>
    Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not carry device commands to the connection holder.");

    /// <summary>Runs this instance's own <see cref="IInputPlugin.TriggerResyncAsync"/> on the replica that holds the lease on
    /// <paramref name="resourceId"/>, as the device command members do; the typed overload's remarks apply.</summary>
    /// <exception cref="PluginHolderUnavailableException">The call did not run anywhere; it is safe to retry.</exception>
    /// <exception cref="PluginHolderCallUnconfirmedException">The call may have run on the holder.</exception>
    /// <exception cref="PluginHolderCallFailedException">The holder answered with a failure.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled; the call may have run.</exception>
    /// <exception cref="NotSupportedException">The host does not carry calls to the holder.</exception>
    Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            $"{GetType().Name} does not carry resyncs to the connection holder.");
}

/// <summary>A held exclusive lease over one resource. Dispose to release it, so a peer reclaims at once, not after the TTL.
/// Once lost it does not return: close the connection and acquire again.</summary>
public interface IPluginConnectionLease : IAsyncDisposable
{
    /// <summary>The resource id this lease was acquired for.</summary>
    string ResourceId { get; }

    /// <summary>True while this replica still holds the lease. A connection loop that does not observe
    /// <see cref="Lost"/> should poll it and tear the connection down on false, to self-fence after a partition.</summary>
    Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default);

    /// <summary>Cancelled, for good, when the lease is lost, at a fence or a drain start, and at disposal; after a drain starts
    /// the lease stays held until it is disposed. Defaults to a token that never fires, so older implementers keep polling.</summary>
    CancellationToken Lost => CancellationToken.None;
}
