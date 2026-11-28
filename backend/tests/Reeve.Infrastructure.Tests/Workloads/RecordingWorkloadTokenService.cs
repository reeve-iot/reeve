using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;

namespace Reeve.Infrastructure.Tests.Workloads;

internal class RecordingWorkloadTokenService : IWorkloadTokenService
{
    private readonly Dictionary<string, Guid> active = new(StringComparer.Ordinal);
    private int mintCounter;

    public int MintCount { get; private set; }

    public int ResolveCount { get; private set; }

    public int RevokeAllCount { get; private set; }

    public List<Guid> MintedFor { get; } = [];

    public List<(Guid Instance, Guid? Actor)> RevokedFor { get; } = [];

    public List<CapabilityCaller> RevokeCallers { get; } = [];

    public void Seed(string rawToken, Guid instanceId) => active[rawToken] = instanceId;

    public Task<WorkloadTokenMintResult> MintAsync(
        Guid instanceId, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default)
    {
        MintCount++;
        MintedFor.Add(instanceId);
        var raw = $"rwt_minted_{++mintCounter}";
        active[raw] = instanceId;
        return Task.FromResult(new WorkloadTokenMintResult(
            raw, new WorkloadTokenInfo(Guid.NewGuid(), instanceId, "rwt_min", DateTimeOffset.UtcNow, expiresAtUtc, null, true)));
    }

    public Exception? StoreFault { get; set; }

    public Task<WorkloadTokenInfo?> ResolveAsync(string? rawToken, CancellationToken cancellationToken = default)
        => StoreFault is null ? ResolveStrictAsync(rawToken, cancellationToken) : Task.FromResult<WorkloadTokenInfo?>(null);

    public Task<WorkloadTokenInfo?> ResolveStrictAsync(string? rawToken, CancellationToken cancellationToken = default)
    {
        ResolveCount++;
        if (StoreFault is { } fault)
        {
            return Task.FromException<WorkloadTokenInfo?>(fault);
        }

        return Task.FromResult(rawToken is not null && active.TryGetValue(rawToken, out var instanceId)
            ? new WorkloadTokenInfo(Guid.NewGuid(), instanceId, "rwt_act", DateTimeOffset.UtcNow, null, null, true)
            : null);
    }

    public virtual Task<WorkloadTokenRevocationResult> RevokeAllForInstanceAsync(
        Guid instanceId, Guid? actorUserId = null, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
    {
        RevokeAllCount++;
        RevokeCallers.Add(caller);
        RevokedFor.Add((instanceId, actorUserId));
        foreach (var raw in active.Where(entry => entry.Value == instanceId).Select(entry => entry.Key).ToList())
        {
            active.Remove(raw);
        }

        return Task.FromResult(WorkloadTokenRevocationResult.Empty(instanceId));
    }

    public Task<WorkloadTokenInfo> EnsureSeededTokenAsync(
        Guid instanceId, string rawToken, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("the credential port must not seed");

    public Task<WorkloadTokenMintResult> RotateAsync(
        Guid instanceId, Guid? actorUserId = null, DateTimeOffset? expiresAtUtc = null, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
        => throw new NotSupportedException("the credential port must not rotate");

    public Task<WorkloadTokenRevocationResult> RevokeAsync(
        Guid instanceId, Guid tokenId, Guid? actorUserId = null, CancellationToken cancellationToken = default, CapabilityCaller caller = CapabilityCaller.Actor)
        => throw new NotSupportedException("the credential port must not revoke one token by id");

    public Task<IReadOnlyList<WorkloadTokenInfo>> ListForInstanceAsync(
        Guid instanceId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("the credential port must not list");

    public Task<IReadOnlyList<WorkloadTokenInfo>> GetNearExpiryAsync(
        DateTimeOffset utcNow, TimeSpan window, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("the credential port must not read expiry");
}
