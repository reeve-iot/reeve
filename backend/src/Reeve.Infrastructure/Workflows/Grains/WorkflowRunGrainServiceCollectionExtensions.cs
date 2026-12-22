#pragma warning disable RWMACHINE001
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class WorkflowRunGrainServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflowRunGrain(this IServiceCollection services)
    {
        services.TryAddSingleton<IWorkflowBlockPools, WorkflowBlockPools>();
        services.AddSingleton<WorkflowRunEligibility>();
        services.AddSingleton<WorkflowRunKernels>();
        services.AddSingleton<IWorkflowRunKernels>(provider => provider.GetRequiredService<WorkflowRunKernels>());
        services.AddBackendSiloService<IWorkflowRunKernels>();
        services.AddBackendSiloService<IMachineRunStore>();
        return services;
    }

    public static ISiloBuilder AddWorkflowRunGrain(this ISiloBuilder silo)
    {
        silo.Services.AddOptions<WorkflowRunGrainOptions>();
        silo.Services.AddSingleton<WorkflowRunStop>();
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(sp => sp.GetRequiredService<WorkflowRunStop>());
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>, WorkflowRunBootSweep>();
        return silo;
    }
}
