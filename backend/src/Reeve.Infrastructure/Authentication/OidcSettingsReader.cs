using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Authentication.Reconciling;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Infrastructure.Authentication;

public sealed class OidcSettingsReader(
    IClusterGenerations generations,
    IClusterScopeAccessor scopes,
    IntegrationSettingsStore store,
    IFeatureConfig<OidcConfig> feature,
    ManagedOidcLocalLogin localLogin) : IOidcSettingsReader
{
    public async Task<OidcConfig> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (feature.IsManaged) return localLogin.Effective(feature.TryGet() ?? OidcConfig.Unset);
        if (PinnedCurrent() is { } pinned) return pinned;
        return OidcSettingsResolver.ToConfig(await store.GetOidcAsync(cancellationToken));
    }

    private OidcConfig? PinnedCurrent()
    {
        if (scopes.Current is not null) return Current();
        using var scope = scopes.BeginUnitOfWork();
        return Current();
    }

    private OidcConfig? Current() =>
        generations.TryPin() is { } pin && ReferenceEquals(pin, generations.Current)
            ? pin.Get(OidcReconciler.Type) as OidcConfig
            : null;
}
