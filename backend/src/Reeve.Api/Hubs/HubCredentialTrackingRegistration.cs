using Microsoft.AspNetCore.SignalR;

namespace Reeve.Api.Hubs;

public static class HubCredentialTrackingRegistration
{
    public static IServiceCollection AddHubCredentialTracking(this IServiceCollection services)
    {
        services.Configure<HubOptions>(options => options.AddFilter<CredentialTrackingHubFilter>());
        return services;
    }
}
