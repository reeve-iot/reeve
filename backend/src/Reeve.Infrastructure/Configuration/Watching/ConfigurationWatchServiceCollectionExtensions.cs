using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Watching;

public static class ConfigurationWatchServiceCollectionExtensions
{
    public static IServiceCollection AddConfigurationWatch(this IServiceCollection services) =>
        services.AddSingleton<IInterceptor>(sp => new ConfigChangeInterceptor(
            sp.GetRequiredService<IConfigChanges>, sp.GetRequiredService<ILogger<ConfigChangeInterceptor>>()));
}
