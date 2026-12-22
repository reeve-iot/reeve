namespace Reeve.Infrastructure.Plugins.Repairs;

internal sealed record RepairFlowSession
{
    public required string FlowId { get; init; }
    public required Guid UserId { get; init; }
    public required Guid IssueId { get; init; }
    public required Guid PluginInstanceId { get; init; }
    public required string PluginTypeId { get; init; }
    public required string RepairFlowId { get; init; }
    public required string CurrentStepId { get; init; }

    public required Dictionary<string, Dictionary<string, object?>> PriorStepAnswers { get; init; }

    public required Dictionary<string, HashSet<string>> SensitiveFieldsByStep { get; init; }
}
