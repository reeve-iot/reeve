namespace Reeve.PluginAbstractions.Configuration;

/// <summary>Optional interface for plugins needing multi-step configuration (OAuth, pairing flows, conditional
/// fields) — the framework prefers it over the flat-form path when <see cref="StartStep"/> is non-null. Answers and results hold
/// JSON-shaped values only: a string, a boolean, a number, null or a JsonElement. See the plugin authoring guide.</summary>
public interface IConfigFlowFactory
{
    /// <summary>The first step to present. Null opts out of multi-step config for this plugin type (falls back
    /// to the flat-form path). Evaluated ONCE at plugin load time to set the plugin's capability flag.</summary>
    ConfigFlowStep? StartStep { get; }

    /// <summary>Called each time the user submits a step; branch on <paramref name="stepId"/> and return a
    /// <see cref="ConfigFlowResult"/> variant. Avoid throwing for expected conditions — return Error/Retry instead. <paramref name="answers"/>' sensitive fields are decrypted and valid only within this call; each answer is a string or a JsonElement.</summary>
    Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        CancellationToken ct);

    /// <summary>Called, at most once and best-effort, when the host ends the flow without a Finish or Error from the plugin:
    /// abort, timeout, expiry, failure. It may run on another replica, is time-bounded, and a throw is only logged.</summary>
    ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}
