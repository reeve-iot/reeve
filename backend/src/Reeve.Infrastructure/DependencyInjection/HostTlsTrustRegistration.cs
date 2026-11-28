using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Security;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.DependencyInjection;

public static class HostTlsTrustRegistration
{
    public static IServiceCollection AddHostTlsTrust(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(HostTlsTrust)))
        {
            return services;
        }

        services.AddOptions<TlsOptions>().Bind(configuration.GetSection(TlsOptions.SectionName));
        services.AddSingleton<HostTlsTrust>();
        services.AddSingleton<IHostTlsTrust>(sp => sp.GetRequiredService<HostTlsTrust>());
        services.TryAddSingleton<ITlsRejectionSink, LoggedTlsRejectionSink>();
        services.TryAddSingleton<CertificateRejectionAlertReporter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter, HostTlsHandlerBuilderFilter>());
        return services;
    }
}
