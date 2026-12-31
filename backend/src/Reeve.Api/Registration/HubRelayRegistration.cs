using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Api.Realtime;
using Reeve.Infrastructure.BackendCluster.Link;

namespace Reeve.Api.Registration;

internal static class HubRelayRegistration
{
    public static void AddReeveHubRelay(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<HubPeers>();
        services.AddSingleton(typeof(HubAudience<>));
        services.AddSingleton(typeof(HubLifetimeManager<>), typeof(RelayHubLifetimeManager<>));
        services.AddSingleton(typeof(HubConnectionHandler<>), typeof(RelayHubConnectionHandler<>));
        services.AddReplicaRequestHandler<HubAudienceChangedHandler, HubAudienceChanged, HubAudienceHeard>();
    }
}
