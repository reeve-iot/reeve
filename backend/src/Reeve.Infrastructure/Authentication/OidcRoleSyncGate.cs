using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Authentication;

public sealed class OidcRoleSyncGate(IFeatureConfig<OidcConfig> config)
{
    public bool RulesOut(Guid providerId) =>
        config.TryGet() is { } oidc && !oidc.Providers.Any(provider => provider.Id == providerId && provider.UseIdpRoles);
}
