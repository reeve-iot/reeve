using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.EntityFrameworkCore.Persistence;

namespace Reeve.Infrastructure.Changes;

public static class ChangeWatchServiceCollectionExtensions
{
    public static IServiceCollection AddChangeWatch(this IServiceCollection services)
    {
        services.AddSingleton(sp => new ChangeInterceptor(
            sp.GetRequiredService<IChangeChannel>, sp.GetRequiredService<ILogger<ChangeInterceptor>>()));
        services.AddSingleton<IInterceptor>(sp => sp.GetRequiredService<ChangeInterceptor>());
        services.AddSingleton<IInterceptor>(BulkWriteTagger.Shared);
        services.ConfigureDbContext<ReeveDbContext>(options => options.UseChangeUpsertRunner());
        services.ConfigureDbContext<ReeveReadDbContext>(options => options.UseChangeUpsertRunner());
        services.ConfigureDbContext<WorkloadsDbContext>(
            (sp, options) => options.AddChangeInterceptor(sp.GetRequiredService<ChangeInterceptor>()));
        return services;
    }

    internal static TBuilder AddChangeInterceptor<TBuilder>(this TBuilder options, ChangeInterceptor interceptor)
        where TBuilder : DbContextOptionsBuilder
    {
        options.AddInterceptors(interceptor, BulkWriteTagger.Shared);
        options.UseChangeUpsertRunner();
        return options;
    }

    internal static void UseChangeUpsertRunner(this DbContextOptionsBuilder options) =>
        options.ReplaceUpsertCommandRunner<ChangeUpsertCommandRunner>();
}
