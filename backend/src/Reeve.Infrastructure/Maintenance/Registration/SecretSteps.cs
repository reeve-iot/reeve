using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Maintenance.Registration;

internal static class SecretSteps
{
    public static IServiceCollection AddSecretSteps(this IServiceCollection services, IConfiguration configuration)
    {
        var secrets = configuration.GetSection(SecretReferenceOptions.SectionName).Get<SecretReferenceOptions>() ?? new();
        return services.AddMaintenanceStep<SecretReferencesStep>(
            SecretReferencesStep.Name,
            TimeSpan.FromSeconds(Math.Clamp(secrets.RefreshIntervalSeconds, 30, 86400)),
            TimeSpan.FromMinutes(5));
    }
}
