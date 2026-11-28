using Reeve.Application.Configuration;
using Reeve.Infrastructure.Integrations;

namespace Reeve.Tests.Shared;

internal sealed class OidcConfigFromStore(IntegrationSettingsStore store) : IOidcSettingsReader
{
    public async Task<OidcConfig> ReadAsync(CancellationToken cancellationToken = default) =>
        OidcSettingsResolver.ToConfig(await store.GetOidcAsync(cancellationToken));
}
