namespace Reeve.PluginAbstractions.Configuration;

/// <summary>Base type for all config-flow results returned by <see cref="IConfigFlowFactory.SubmitAsync"/>.
/// See docs/development/plugin-authoring.md for usage examples.</summary>
public abstract record ConfigFlowResult
{
    private ConfigFlowResult() { }

    /// <summary>Advance to the next step.</summary>
    public sealed record NextStep(ConfigFlowStep Step) : ConfigFlowResult;

    /// <summary>The flow is complete; the server creates a PluginInstance from <see cref="FinalConfig"/>
    /// (sensitive fields encrypted). A non-string value on a <c>Sensitive=true</c> field may corrupt the ciphertext. Every value
    /// is JSON-shaped: a string, a boolean, a number, null or a JsonElement.</summary>
    public sealed record Finish(Dictionary<string, object?> FinalConfig) : ConfigFlowResult;

    /// <summary>The submitted answer was invalid; re-render the current step with <paramref name="Message"/>.
    /// The flow is not invalidated — the user can correct their input and resubmit.</summary>
    public sealed record Retry(string Message) : ConfigFlowResult;

    /// <summary>A fatal, unrecoverable error; the flow is invalidated and the user must start over.
    /// Prefer <see cref="Retry"/> for correctable input errors.</summary>
    public sealed record Error(string Message) : ConfigFlowResult;

    /// <summary>The awaited external event has not yet occurred; the client waits <paramref name="IntervalMs"/>
    /// milliseconds and resubmits.</summary>
    public sealed record Poll(string StepId, int IntervalMs) : ConfigFlowResult;
}
