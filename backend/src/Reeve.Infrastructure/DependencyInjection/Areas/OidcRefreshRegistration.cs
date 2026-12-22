using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication.OidcRefresh;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    internal static IServiceCollection AddOidcSessionRefresh(this IServiceCollection services)
    {
        services.AddSingleton<IOidcSessionRefresh, OidcSessionRefresh>();
        services.AddBackendSiloService<PostgresSessionStore>();
        services.AddBackendSiloService<SessionTokenProtector>();
        return services;
    }
}
