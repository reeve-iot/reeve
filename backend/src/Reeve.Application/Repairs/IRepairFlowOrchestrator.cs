using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Repairs;

public interface IRepairFlowOrchestrator
{
    Task<RepairFlowStartResult> StartAsync(Guid userId, Guid issueId, CancellationToken cancellationToken);

    Task<RepairFlowSubmitResult> SubmitAsync(
        Guid userId,
        string flowId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken cancellationToken);

    Task<FlowPlacement> GetPlacementAsync(Guid userId, string flowId, CancellationToken cancellationToken);

    Task<Guid> GetIssueIdAsync(Guid userId, string flowId, CancellationToken cancellationToken);

    Task<bool> TryAdoptAsync(string flowId, ReplicaProcess? from, CancellationToken cancellationToken);

    Task AbortAsync(Guid userId, string flowId, CancellationToken cancellationToken);
}

public sealed record RepairFlowStartResult(string FlowId, ConfigFlowStep FirstStep);

public abstract record RepairFlowSubmitResult
{
    private RepairFlowSubmitResult() { }
    public sealed record NextStep(ConfigFlowStep Step) : RepairFlowSubmitResult;
    public sealed record Done : RepairFlowSubmitResult;
    public sealed record Retry(string Message) : RepairFlowSubmitResult;
    public sealed record Error(string Message) : RepairFlowSubmitResult;
    public sealed record Poll(string StepId, int IntervalMs) : RepairFlowSubmitResult;
}

public sealed class RepairFlowNotFoundException(string flowId) : Exception($"Repair flow '{flowId}' not found or expired.")
{
    public string FlowId { get; } = flowId;
}

public sealed class RepairFlowAccessDeniedException(string flowId) : Exception($"Access to repair flow '{flowId}' is denied.")
{
    public string FlowId { get; } = flowId;
}
