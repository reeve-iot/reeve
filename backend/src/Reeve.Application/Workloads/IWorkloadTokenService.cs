using Reeve.Application.Configuration;
using Reeve.Contracts.Workloads;

namespace Reeve.Application.Workloads;

public sealed record WorkloadTokenMintResult(string RawToken, WorkloadTokenInfo Token);

public sealed record WorkloadTokenRevocationResult(Guid InstanceId, IReadOnlyList<Guid> RevokedTokenIds)
{
    public bool Any => RevokedTokenIds.Count > 0;

    public static WorkloadTokenRevocationResult Empty(Guid instanceId) => new(instanceId, Array.Empty<Guid>());
}

public abstract record WorkloadTokenRotationResult
{
    private WorkloadTokenRotationResult()
    {
    }

    public sealed record Rotated(WorkloadTokenMintResult Mint) : WorkloadTokenRotationResult;

    public sealed record UpdateInProgress(Guid ActiveIntentId) : WorkloadTokenRotationResult;
}

public interface IWorkloadTokenService
{
    Task<WorkloadTokenMintResult> MintAsync(Guid instanceId, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default);

    Task<WorkloadTokenInfo?> ResolveAsync(string? rawToken, CancellationToken cancellationToken = default);

    Task<WorkloadTokenInfo?> ResolveStrictAsync(string? rawToken, CancellationToken cancellationToken = default);

    Task<WorkloadTokenRotationResult> RotateAsync(Guid instanceId, Guid? actorUserId = null, DateTimeOffset? expiresAtUtc = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(Guid instanceId, Guid? actorUserId = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<WorkloadTokenRevocationResult> RevokeAsync(Guid instanceId, Guid tokenId, Guid? actorUserId = null, CapabilityCaller caller = CapabilityCaller.Actor, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(Guid instanceId, CancellationToken cancellationToken = default);
}
