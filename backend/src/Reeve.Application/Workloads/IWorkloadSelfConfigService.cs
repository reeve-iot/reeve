using Reeve.Contracts.Workloads;

namespace Reeve.Application.Workloads;

public interface IWorkloadSelfConfigService
{
    Task<WorkloadSelfConfigResult> GetSelfAsync(Guid instanceId, CancellationToken cancellationToken = default);
}

public enum WorkloadSelfConfigOutcome
{
    Success = 0,

    NotFound = 1,

    NotConsented = 2,
}

public sealed record WorkloadSelfConfigResult
{
    public required WorkloadSelfConfigOutcome Outcome { get; init; }

    public WorkloadSelfResponse? Response { get; init; }

    public static WorkloadSelfConfigResult NotFound() => new() { Outcome = WorkloadSelfConfigOutcome.NotFound };

    public static WorkloadSelfConfigResult NotConsented() => new() { Outcome = WorkloadSelfConfigOutcome.NotConsented };

    public static WorkloadSelfConfigResult Success(WorkloadSelfResponse response) =>
        new() { Outcome = WorkloadSelfConfigOutcome.Success, Response = response };
}
