namespace Reeve.PluginAbstractions.Configuration;

/// <summary>How an options flow — the config flow the host runs to reconfigure an existing instance — hands
/// the plugin the instance's current configuration.</summary>
public static class OptionsFlow
{
    /// <summary>The <see cref="ConfigFlowContext.PriorStepAnswers"/> entry that holds the instance's current
    /// configuration in an options flow, keyed by field name. It is present on every submit of the flow,
    /// including after the operator goes back a step, and absent in a flow that creates an instance.</summary>
    public const string PriorAnswersKey = "__options_flow_prior__";

    /// <summary>The value that stands in for a sensitive field's current value in the
    /// <see cref="PriorAnswersKey"/> entry. A field that a finish returns with this value keeps its stored value.</summary>
    public const string RedactedValue = "***REDACTED***";
}
