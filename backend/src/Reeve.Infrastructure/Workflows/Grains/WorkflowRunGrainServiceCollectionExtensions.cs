#pragma warning disable RWMACHINE001
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Grains;

internal static class WorkflowRunGrainServiceCollectionExtensions
{
    public static IServiceCollection AddWorkflowRunGrain(this IServiceCollection services)
    {
        services.TryAddSingleton<IWorkflowBlockPools, WorkflowBlockPools>();
        services.AddSingleton<WorkflowRunEligibility>();
        services.AddSingleton<WorkflowRunScripting>();
        services.AddSingleton<WorkflowLinkRoots>();
        services.TryAddSingleton<IWorkflowRunMetrics, WorkflowRunMetrics>();
        services.AddSingleton<IMachineProgramSource>(provider => new WorkflowRunProgramSource(
            provider.GetRequiredService<WorkflowLinkRoots>(),
            provider.GetRequiredService<WorkflowRunScripting>(),
            provider.GetRequiredService<TimeProvider>(),
            TimeSpan.FromSeconds(
                provider.GetRequiredService<IOptions<WorkflowOptions>>().Value.Engine.RefusedReplayGiveUpAfterSeconds)));
        services.AddSingleton(provider =>
            ActivatorUtilities.CreateInstance<WorkflowRunKernels>(provider, provider.GetWorkflowExecutorOptions()));
        services.AddSingleton<IWorkflowRunKernels>(provider => provider.GetRequiredService<WorkflowRunKernels>());
        services.AddBackendSiloService<IWorkflowRunKernels>();
        services.AddBackendSiloService<IMachineRunStore>();
        services.AddBackendSiloExtension(silo => silo.AddWorkflowRunGrain());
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
