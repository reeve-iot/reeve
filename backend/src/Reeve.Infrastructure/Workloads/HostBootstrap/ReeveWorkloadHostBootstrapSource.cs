using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Configuration;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class ReeveWorkloadHostBootstrapSource : IWorkloadHostBootstrapSource
{
    public const string ExternalGatewayUrlRequired =
        "The manual externalGatewayUrl is required and must be valid before artifacts can be rendered.";

    private readonly IWorkloadGatewaySettingsReader gatewaySettings;
    private readonly GatewayBaseUrlBuilder gatewayBaseUrls;
    private readonly string trustedCaCertificates;
    private readonly IPluginPoolWorkloads pools;
    private readonly IWorkloadInstanceRepository instances;

    public ReeveWorkloadHostBootstrapSource(
        IWorkloadGatewaySettingsReader gatewaySettings, GatewayBaseUrlBuilder gatewayBaseUrls,
        IOptions<TlsOptions> trustedCaOptions, IPluginPoolWorkloads pools, IWorkloadInstanceRepository instances)
    {
        this.pools = pools ?? throw new ArgumentNullException(nameof(pools));
        this.instances = instances ?? throw new ArgumentNullException(nameof(instances));
        this.gatewaySettings = gatewaySettings ?? throw new ArgumentNullException(nameof(gatewaySettings));
        this.gatewayBaseUrls = gatewayBaseUrls ?? throw new ArgumentNullException(nameof(gatewayBaseUrls));
        ArgumentNullException.ThrowIfNull(trustedCaOptions);
        trustedCaCertificates = TlsOptions.Normalize(trustedCaOptions.Value.TrustedCaCertificates);
    }

    public async Task<WorkloadHostBootstrapResult> GetAsync(
        WorkloadHostBootstrapRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var pool = await pools.FindAsync(request.InstanceId, cancellationToken).ConfigureAwait(false);
        if (pool.IsPool && pool.Pool is null)
        {
            return WorkloadHostBootstrapResult.Refused(PluginPoolWorkload.PoolGoneText);
        }

        var row = await gatewaySettings.ReadAsync(cancellationToken).ConfigureAwait(false);
        string? baseUrl;
        if (request.Audience == WorkloadBootstrapAudience.HandApplied)
        {
            var verdict = ExternalGatewayUrlValidation.Validate(row.ManualExternalGatewayUrl);
            if (!verdict.Ok)
            {
                return WorkloadHostBootstrapResult.Refused(verdict.FirstError ?? ExternalGatewayUrlRequired);
            }

            baseUrl = verdict.NormalizedUrl ?? row.ManualExternalGatewayUrl;
        }
        else
        {
            baseUrl = gatewayBaseUrls.BaseUrlFor(request.Provider, row, request.HostNetwork);
        }

        var mediaPlane = !pool.IsPool && await IsMediaPlaneAsync(request.InstanceId, cancellationToken).ConfigureAwait(false);
        var provisioned = pool.IsPool
            ? PluginPoolApplication.Provisioned
            : mediaPlane ? MediaPlaneApplication.Provisioned : ReeveCredentials.Provisioned;
        IReadOnlyList<ResolvedEnvVar> carried = pool.IsPool || mediaPlane
            ? [.. provisioned.Select(credential => CarriedEnv(credential, request.SecretName))]
            : [];

        return new WorkloadHostBootstrapResult
        {
            Values = ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs
            {
                InstanceId = request.InstanceId,
                GatewayBaseUrl = baseUrl,
                BackendBaseUrl = baseUrl,
                TrustedCaCertificates = trustedCaCertificates,
            }),
            HostEnv = pool.Pool is { } placed
                ? [.. ReeveHostEnv.Contribute(request.Extensions), PluginPoolApplication.PoolIdOf(placed.PoolId), .. carried]
                : [.. ReeveHostEnv.Contribute(request.Extensions), .. carried],
            ProvisionedCredentials = provisioned,
        };
    }

    private static ResolvedEnvVar CarriedEnv(ProvisionedCredential credential, string secretName) => new()
    {
        Name = credential.Name,
        Kind = ResolvedEnvKind.SecretRef,
        SecretRef = string.IsNullOrEmpty(secretName) ? null : secretName,
        CredentialId = credential.CredentialId,
    };

    private async Task<bool> IsMediaPlaneAsync(Guid instanceId, CancellationToken cancellationToken) =>
        await instances.GetByIdAsync(instanceId, cancellationToken).ConfigureAwait(false) is { } row
        && string.Equals(row.GroupId, MediaPlaneApplication.TypeId, StringComparison.Ordinal);
}
