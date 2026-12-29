using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Configuration.Watching;

public static class ConfigurationWatchServiceCollectionExtensions
{
    public static IServiceCollection AddConfigurationWatch(this IServiceCollection services)
    {
        services.AddSingleton(sp => new ConfigChangeInterceptor(
            sp.GetRequiredService<IConfigChanges>, sp.GetRequiredService<ILogger<ConfigChangeInterceptor>>()));
        services.AddSingleton<IInterceptor>(sp => sp.GetRequiredService<ConfigChangeInterceptor>());
        services.ConfigureDbContext<WorkloadsDbContext>(
            (sp, options) => options.AddInterceptors(sp.GetRequiredService<ConfigChangeInterceptor>()));
        return services;
    }
}
