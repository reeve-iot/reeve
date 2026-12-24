using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.DependencyInjection;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class GatewayEndpointOptions
{
    public const string SectionName = "Workloads:GatewayEndpoint";

    [Required]
    public string BackendServiceName { get; set; } = "reeve-backend";

    [Required]
    public string DefaultNamespace { get; set; } = "reeve";

    [Range(1, 65535)]
    public int BackendPort { get; set; } = 8080;

    [Range(1, 65535)]
    public int? BackendPublishedPort { get; set; }

    [Range(1, 65535)]
    public int BackendServicePort { get; set; } = 80;

    public string? BackendNamespace { get; set; }
}

public static class GatewayEndpointOptionsRegistration
{
    public static IServiceCollection AddGatewayEndpointOptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GatewayEndpointOptions>()
            .Bind(configuration.GetSection(GatewayEndpointOptions.SectionName))
            .ValidateAnnotations<GatewayEndpointOptions, GatewayEndpointOptionsAnnotationsValidator>(GatewayEndpointOptions.SectionName);
        services.AddSingleton<GatewayBaseUrlBuilder>();
        return services;
    }
}

[OptionsValidator]
public sealed partial class GatewayEndpointOptionsAnnotationsValidator : IValidateOptions<GatewayEndpointOptions>;
