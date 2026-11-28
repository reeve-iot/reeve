namespace Reeve.Application.Workloads;

public sealed record WorkloadProviderSwitchPending(
    string DeclaredTarget,
    string? ActiveProvider,
    string? Code,
    string? Reason,
    DateTimeOffset? SinceUtc);

public interface IWorkloadProviderSwitchGate
{
    Task<WorkloadProviderSwitchPending?> ReadAsync(CancellationToken cancellationToken);

    Task EnsureNoneAsync(CancellationToken cancellationToken);
}
