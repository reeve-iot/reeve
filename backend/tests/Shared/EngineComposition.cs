using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Workloads.DependencyInjection;

namespace Reeve.Workloads.Testing;

public static class EngineComposition
{
    public static IServiceCollection AddWorkloadEngineForTest(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDataProtection();

        var builder = services.AddReeveWorkloads(configuration).AddEngine();

        foreach (var missing in builder.FindMissingHostPorts())
        {
            services.AddSingleton(missing.Port, Substitute.For([missing.Port], null));
        }

        return services;
    }
}
