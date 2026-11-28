using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Observability;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class KnownSecretRegistryTestServices
{
    public static IServiceCollection AddKnownSecretRegistry(this IServiceCollection services)
    {
        services.TryAddSingleton(_ => new KnownSecretRegistry());
        services.TryAddSingleton<IKnownSecretRegistry>(sp => sp.GetRequiredService<KnownSecretRegistry>());
        return services;
    }
}
