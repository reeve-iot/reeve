using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

public static class OidcRefreshLeaseServiceCollectionExtensions
{
    public static IServiceCollection AddOidcRefreshLease(this IServiceCollection services)
    {
        services.TryAddSingleton<IOidcRefreshLease, ClusterOidcRefreshLease>();
        return services;
    }
}
