using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Runtime;

namespace Reeve.Api.IntegrationTests.Support;

internal static class PoolClientManifest
{
    public static bool KnowsSiloOn(this IClusterClient client, int siloPort) =>
        client.ServiceProvider.GetRequiredService<IClusterManifestProvider>().Current.Silos.Keys
            .Any(silo => silo.Endpoint.Port == siloPort);
}
