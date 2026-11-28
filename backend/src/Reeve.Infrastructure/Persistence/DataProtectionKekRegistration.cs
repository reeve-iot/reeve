using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Persistence;

public static class DataProtectionKekRegistration
{
    public static IServiceCollection AddDataProtectionKekEncryptor(this IServiceCollection services)
    {
        services.AddSingleton<DataProtectionKekContext>();
        services.AddOptions<KeyManagementOptions>()
            .Configure<DataProtectionKekContext>((options, kekContext) =>
            {
                if (kekContext.IsConfigured) options.XmlEncryptor = kekContext.CreateEncryptor();
            })
            .PostConfigure<DataProtectionKekContext>((options, kekContext) =>
            {
                if (options.XmlRepository is not null)
                    options.XmlRepository = new DataProtectionKekXmlRepository(options.XmlRepository, kekContext);
            });
        return services;
    }
}
