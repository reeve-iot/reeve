using Microsoft.Extensions.DependencyInjection;

namespace Reeve.Infrastructure.Workflows.Waking;

internal static class WorkflowRunWakingServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflowRunWaking(this IServiceCollection services)
    {
        services.AddSingleton<IWorkflowRunWaker, WorkflowRunWaker>();
        return services.AddSingleton<IHelperWaitingRuns, HelperWaitingRuns>();
    }
}
