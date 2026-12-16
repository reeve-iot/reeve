using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadCredentialPort : IWorkloadCredentialPort
{
    private readonly IWorkloadTokenService tokenService;
    private readonly IPluginPoolWorkloads pools;
    private readonly PoolTokenProtector poolTokens;
    private readonly IMediaPlaneCredentials mediaPlane;

    public WorkloadCredentialPort(
        IWorkloadTokenService tokenService, IPluginPoolWorkloads pools, PoolTokenProtector poolTokens, IMediaPlaneCredentials mediaPlane)
    {
        this.tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
        this.pools = pools ?? throw new ArgumentNullException(nameof(pools));
        this.poolTokens = poolTokens ?? throw new ArgumentNullException(nameof(poolTokens));
        this.mediaPlane = mediaPlane ?? throw new ArgumentNullException(nameof(mediaPlane));
    }

    public async Task<string?> ResolveOrMintAsync(
        Guid instanceId, string credentialId, string? existingMaterial, CancellationToken cancellationToken = default)
    {
        if (string.Equals(credentialId, PluginPoolApplication.PoolTokenCredential, StringComparison.Ordinal))
        {
            return await PoolTokenAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(credentialId, MediaPlaneApplication.PasswordCredential, StringComparison.Ordinal))
        {
            return (await mediaPlane.EnsureAsync(cancellationToken).ConfigureAwait(false)).Password;
        }

        if (!string.Equals(credentialId, ReeveCredentials.GatewayToken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Reeve issues no workload credential with id '{credentialId}'; it issues '{ReeveCredentials.GatewayToken}' "
                + $"and, to a plugin pool's workload, '{PluginPoolApplication.PoolTokenCredential}' and to the media plane, "
                + $"'{MediaPlaneApplication.PasswordCredential}'.");
        }

        if (!string.IsNullOrEmpty(existingMaterial))
        {
            var active = await tokenService.ResolveStrictAsync(existingMaterial, cancellationToken).ConfigureAwait(false);
            if (active is not null && active.InstanceId == instanceId)
            {
                return existingMaterial;
            }
        }

        var mint = await tokenService.MintAsync(instanceId, cancellationToken: cancellationToken).ConfigureAwait(false);
        return mint.RawToken;
    }

    private async Task<string> PoolTokenAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        var found = await pools.FindAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (found.Pool is not { } pool)
        {
            throw new InvalidOperationException(found.IsPool
                ? PluginPoolWorkload.PoolGoneText
                : $"The workload {instanceId} is not a plugin pool's workload, so it is given no pool token.");
        }

        return poolTokens.Unprotect(pool.PoolId, pool.ProtectedToken);
    }

    public Task RevokeAllAsync(Guid instanceId, Guid? actorUserId = null, CancellationToken cancellationToken = default)
        => tokenService.RevokeAllForInstanceAsync(instanceId, actorUserId, CapabilityCaller.System, cancellationToken);
}
