using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class SecretSteps
{
    public static IServiceCollection AddSecretSteps(this IServiceCollection services, IConfiguration configuration) => services;
}
