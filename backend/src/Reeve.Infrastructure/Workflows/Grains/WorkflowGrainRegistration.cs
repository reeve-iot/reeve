#pragma warning disable RWMACHINE001

using Microsoft.Extensions.DependencyInjection;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class WorkflowGrainRegistration
{
    public static IServiceCollection AddWorkflowGrains(this IServiceCollection services)
    {
        services.AddSingleton<WorkflowAdmissionRecorder>();
        services.AddBackendSiloService<IMachineRunStore>();
        services.AddBackendSiloService<WorkflowAdmissionRecorder>();
        services.AddBackendSiloExtension(silo => silo.AddWorkflowBootSweep());
        return services;
    }

    public static ISiloBuilder AddWorkflowBootSweep(this ISiloBuilder silo)
    {
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>, WorkflowBootSweep>();
        return silo;
    }
}
