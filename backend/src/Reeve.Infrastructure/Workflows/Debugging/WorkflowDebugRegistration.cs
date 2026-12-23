using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Workflows.Debugging;

internal static class WorkflowDebugRegistration
{
    public static IServiceCollection AddWorkflowDebugging(this IServiceCollection services)
    {
        services.AddSingleton<WorkflowDebugRecorder>();
        services.AddBackendSiloService<WorkflowDebugRecorder>();
        services.AddSingleton<IWorkflowDebugSessions, MachineDebugSessions>();
        return services;
    }
}
