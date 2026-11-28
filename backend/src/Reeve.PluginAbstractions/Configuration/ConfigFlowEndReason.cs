namespace Reeve.PluginAbstractions.Configuration;

/// <summary>Why the host ended a flow the plugin did not end itself, as passed to <c>OnFlowEndedAsync</c>.
/// A flow the plugin ends by returning Finish or Error is never reported. Append new values; never renumber.</summary>
public enum ConfigFlowEndReason
{
    /// <summary>The operator abandoned the flow.</summary>
    Aborted = 0,

    /// <summary>A step ran past the host's time bound and the host dropped the flow; the step's work may still be running.</summary>
    TimedOut = 1,

    /// <summary>The flow outlived its idle lifetime.</summary>
    Expired = 2,

    /// <summary>The host dropped the flow after a failure the plugin did not report as a result: its step threw, or the host could not read the flow's answers.</summary>
    Failed = 3,
}
