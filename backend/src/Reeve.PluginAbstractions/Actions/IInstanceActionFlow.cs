using Reeve.PluginAbstractions.Configuration;

namespace Reeve.PluginAbstractions.Actions;

/// <summary>A multi-step action flow run against a LIVE plugin instance. Unlike an options flow it completes IN
/// PLACE: the host never creates or updates an instance, and the plugin acts inside <see cref="SubmitAsync"/>.</summary>
public interface IInstanceActionFlow
{
    /// <summary>The stable identifier for this action, unique within the plugin; the host matches the
    /// caller-supplied <c>actionId</c> against it to dispatch the flow.</summary>
    string ActionId { get; }

    /// <summary>Operator-facing label shown on the instance's action menu.</summary>
    string Label { get; }

    /// <summary>The first step shown when the operator starts the action. <see cref="ConfigFlowStepMode.OAuth2"/>
    /// is NOT supported here — token promotion needs a created instance — and is rejected at start.</summary>
    ConfigFlowStep StartStep { get; }

    /// <summary>Called each time the operator submits a step. Return <see cref="ConfigFlowResult.Finish"/> when
    /// the action is complete; an empty config dictionary is fine, since no instance is created.</summary>
    Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken cancellationToken);

    /// <summary>The client capability a client must have to run this flow, or null when any client can. Clients
    /// list only the flows whose capability they support; the host passes the value through and knows none.</summary>
    string? RequiredClientCapability => null;

    /// <summary>Called, at most once and best-effort, when the host ends the flow without a Finish or Error from the plugin:
    /// abort, timeout, expiry, failure. It may run on another replica, is time-bounded, and a throw is only logged.</summary>
    ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
        => ValueTask.CompletedTask;
}
