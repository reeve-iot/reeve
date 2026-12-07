using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads;

public sealed class WorkloadCredentialPort : IWorkloadCredentialPort
{
    private readonly IWorkloadTokenService tokenService;

    public WorkloadCredentialPort(IWorkloadTokenService tokenService)
        => this.tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));

    public async Task<string?> ResolveOrMintAsync(
        Guid instanceId, string credentialId, string? existingMaterial, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(credentialId, ReeveCredentials.GatewayToken, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Reeve issues no workload credential with id '{credentialId}'; the only one is '{ReeveCredentials.GatewayToken}'.");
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

    public Task RevokeAllAsync(Guid instanceId, Guid? actorUserId = null, CancellationToken cancellationToken = default)
        => tokenService.RevokeAllForInstanceAsync(instanceId, actorUserId, cancellationToken, CapabilityCaller.System);
}
