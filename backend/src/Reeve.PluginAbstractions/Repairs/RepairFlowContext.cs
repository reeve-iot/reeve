namespace Reeve.PluginAbstractions.Repairs;

/// <summary>Contextual data available to a plugin's <see cref="IRepairFlow.SubmitAsync"/> call.</summary>
public sealed class RepairFlowContext
{
    /// <summary>Unique identifier for this repair-flow session.</summary>
    public required string FlowId { get; init; }

    /// <summary>The user who started the repair flow.</summary>
    public required Guid UserId { get; init; }

    /// <summary>The plugin instance the repair is scoped to.</summary>
    public required Guid PluginInstanceId { get; init; }

    /// <summary>The repair flow identifier as registered on <see cref="IRepairFlow.RepairFlowId"/>.</summary>
    public required string RepairFlowId { get; init; }

    /// <summary>The issue id this flow is repairing (the id of its alert).</summary>
    public required Guid IssueId { get; init; }

    /// <summary>Decrypted prior-step answers, keyed by step id then field name. Valid only for the
    /// duration of <c>SubmitAsync</c>.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> PriorStepAnswers { get; init; }

    /// <summary>The plugin's own host services, including <see cref="IPluginHostServices.IssueRegistry"/>
    /// so the repair can clear the issue.</summary>
    public required IPluginHostServices HostServices { get; init; }
}
