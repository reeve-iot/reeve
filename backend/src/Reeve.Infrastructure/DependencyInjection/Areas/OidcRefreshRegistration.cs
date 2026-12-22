using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.OidcRefresh;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterOidcRefresh(IServiceCollection services)
    {
        services.AddSingleton<OidcRoleSyncGate>();
        services.AddSingleton<IOidcSessionRefresh, NoOidcSessionRefresh>();
    }
}
