using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Api.Services;

public static class WorkflowWatcherServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflowWatcherServices(this IServiceCollection services)
    {
        services.AddSingleton<IWorkflowWatcherRegistry, RedisWorkflowWatcherRegistry>();
        services.AddSingleton<WorkflowWatcherLeaseService>();
        services.AddHostedService<WorkflowWatcherLeaseService>(provider =>
            provider.GetRequiredService<WorkflowWatcherLeaseService>());
        return services;
    }
}
