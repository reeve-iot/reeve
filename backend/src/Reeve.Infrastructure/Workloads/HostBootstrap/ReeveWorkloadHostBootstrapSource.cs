using Microsoft.Extensions.Options;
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

    public ReeveWorkloadHostBootstrapSource(
        IWorkloadGatewaySettingsReader gatewaySettings, GatewayBaseUrlBuilder gatewayBaseUrls,
        IOptions<TlsOptions> trustedCaOptions)
    {
        this.gatewaySettings = gatewaySettings ?? throw new ArgumentNullException(nameof(gatewaySettings));
        this.gatewayBaseUrls = gatewayBaseUrls ?? throw new ArgumentNullException(nameof(gatewayBaseUrls));
        ArgumentNullException.ThrowIfNull(trustedCaOptions);
        trustedCaCertificates = TlsOptions.Normalize(trustedCaOptions.Value.TrustedCaCertificates);
    }

    public async Task<WorkloadHostBootstrapResult> GetAsync(
        WorkloadHostBootstrapRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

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
            baseUrl = gatewayBaseUrls.BaseUrlFor(request.Provider, row);
        }

        return new WorkloadHostBootstrapResult
        {
            Values = ReeveBootstrapValueProvider.Resolve(new ReeveBootstrapInputs
            {
                InstanceId = request.InstanceId,
                GatewayBaseUrl = baseUrl,
                BackendBaseUrl = baseUrl,
                TrustedCaCertificates = trustedCaCertificates,
            }),
            HostEnv = ReeveHostEnv.Contribute(request.Extensions),
            ProvisionedCredentials = ReeveCredentials.Provisioned,
        };
    }
}
