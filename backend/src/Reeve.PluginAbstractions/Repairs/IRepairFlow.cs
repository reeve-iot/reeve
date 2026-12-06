using Reeve.PluginAbstractions.Configuration;

namespace Reeve.PluginAbstractions.Repairs;

/// <summary>A repair flow the operator can run from an alert row on the System status page. Reuses the config-flow multi-step
/// machinery; the difference is who initiates it and that <see cref="SubmitAsync"/> typically clears the issue.</summary>
public interface IRepairFlow
{
    /// <summary>The stable identifier supplied when calling <see cref="IPluginIssueRegistry.RaiseIssueAsync(IssueReport, CancellationToken)"/>;
    /// the host matches it to a registered flow at run time.</summary>
    string RepairFlowId { get; }

    /// <summary>The first step shown when the operator clicks "Fix".</summary>
    ConfigFlowStep StartStep { get; }

    /// <summary>Called each time the operator submits a step; same semantics as <see cref="IConfigFlowFactory.SubmitAsync"/>.
    /// Return <see cref="ConfigFlowResult.Finish"/> (an empty config is fine — no new instance is created) when complete.</summary>
    Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        CancellationToken cancellationToken);
}
