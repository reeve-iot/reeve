using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.DependencyInjection;

public static partial class ServiceCollectionExtensions
{
    private static void RegisterHubCredentials(IServiceCollection services)
    {
        services.TryAddSingleton<IHubCredentialRevocationNotifier, Reeve.Infrastructure.Authentication.ClusterHubCredentialRevocationNotifier>();
    }
}
