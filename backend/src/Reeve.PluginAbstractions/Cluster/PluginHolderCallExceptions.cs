namespace Reeve.PluginAbstractions.Cluster;

/// <summary>Why a call to the connection holder did not run. A later SDK may add values; treat one you do not know as
/// "did not run".</summary>
public enum PluginHolderUnavailableReason
{
    /// <summary>No replica holds a valid lease on the resource, or the holder could not be looked up.</summary>
    NoHolder,

    /// <summary>The holder did not take the call: it was stopping, unreachable or busy, runs a host that does not carry holder
    /// calls, or could not read this call.</summary>
    NotTaken,

    /// <summary>The replica asked no longer holds the lease, or does not run this instance.</summary>
    HolderMoved,

    /// <summary>The call was made while a forwarded call ran on the same async flow on this replica.</summary>
    AlreadyForwarded,
}

/// <summary>Thrown when the host sent a call to the connection holder nowhere, or the holder refused it before running
/// anything. It is safe to retry, including a command that is not idempotent.</summary>
public sealed class PluginHolderUnavailableException(string resourceId, PluginHolderUnavailableReason reason)
    : Exception($"No replica ran the call for the connection resource ({reason}); it is safe to retry.")
{
    /// <summary>The resource id the call was addressed to.</summary>
    public string ResourceId { get; } = resourceId;

    /// <summary>Why the call did not run.</summary>
    public PluginHolderUnavailableReason Reason { get; } = reason;
}

/// <summary>Thrown when the call to the connection holder may have run: no answer arrived in time, the relay failed, or the
/// answer could not be read. Retry only a command that is safe to run twice. It derives from
/// <see cref="TimeoutException"/>, so a command log records it as timed out rather than failed.</summary>
public sealed class PluginHolderCallUnconfirmedException(string resourceId)
    : TimeoutException("The call for the connection resource got no answer from its holder; it may have run.")
{
    /// <summary>The resource id the call was addressed to.</summary>
    public string ResourceId { get; } = resourceId;
}

/// <summary>Thrown when the holder answered the call with a failure: the plugin threw there, or the holder failed while
/// handling it. The failure crosses replicas as a reason code only; the holder's log has the exception.</summary>
public sealed class PluginHolderCallFailedException(string resourceId, string reasonCode)
    : Exception($"The holder of the connection resource answered the call with a failure ({reasonCode}).")
{
    /// <summary>The resource id the call was addressed to.</summary>
    public string ResourceId { get; } = resourceId;

    /// <summary>What failed on the holder: <c>not-supported</c>, <c>invalid-argument</c>, <c>timeout</c>,
    /// <c>forwarded-again</c> (the plugin on the holder threw a <see cref="PluginHolderUnavailableException"/>, for example by
    /// calling a holder member again) or <c>error</c> (anything else, including a host fault on the holder). A later host may
    /// add codes.</summary>
    public string ReasonCode { get; } = reasonCode;
}
