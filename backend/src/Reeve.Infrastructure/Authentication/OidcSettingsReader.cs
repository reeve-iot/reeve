using Reeve.Application.Configuration;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Authentication;

public sealed class OidcSettingsReader(
    IntegrationSettingsStore store,
    IFeatureConfig<OidcConfig> feature,
    ManagedOidcLocalLogin localLogin) : IOidcSettingsReader
{
    public async Task<OidcConfig> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (feature.IsManaged) return localLogin.Effective(feature.TryGet() ?? OidcConfig.Unset);
        return feature.TryGet() ?? OidcSettingsResolver.ToConfig(await store.GetOidcAsync(cancellationToken));
    }
}
