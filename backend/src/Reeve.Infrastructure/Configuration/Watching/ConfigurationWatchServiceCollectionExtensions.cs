using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Configuration.Watching;

public static class ConfigurationWatchServiceCollectionExtensions
{
    public static IServiceCollection AddConfigurationWatch(this IServiceCollection services)
    {
        services.AddSingleton(sp => new ConfigChangeInterceptor(
            sp.GetRequiredService<IConfigChanges>, sp.GetRequiredService<ILogger<ConfigChangeInterceptor>>()));
        services.AddSingleton<IInterceptor>(sp => sp.GetRequiredService<ConfigChangeInterceptor>());
        services.AddSingleton<IInterceptor>(BulkWriteTagger.Shared);
        services.ConfigureDbContext<ReeveDbContext>(options => options.UseConfigUpsertRunner());
        services.ConfigureDbContext<ReeveReadDbContext>(options => options.UseConfigUpsertRunner());
        services.ConfigureDbContext<WorkloadsDbContext>(
            (sp, options) => options.AddConfigChangeInterceptor(sp.GetRequiredService<ConfigChangeInterceptor>()));
        return services;
    }

    internal static TBuilder AddConfigChangeInterceptor<TBuilder>(this TBuilder options, ConfigChangeInterceptor interceptor)
        where TBuilder : DbContextOptionsBuilder
    {
        options.AddInterceptors(interceptor, BulkWriteTagger.Shared);
        options.UseConfigUpsertRunner();
        return options;
    }

    internal static void UseConfigUpsertRunner(this DbContextOptionsBuilder options) =>
        options.ReplaceUpsertCommandRunner<ConfigUpsertCommandRunner>();
}
