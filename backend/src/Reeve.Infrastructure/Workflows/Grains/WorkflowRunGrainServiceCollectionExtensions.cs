using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Hosting;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Machine;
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
        services.AddSingleton<WorkflowPrograms>();
        services.AddScoped<IWorkflowHttpCallRecorder, WorkflowHttpCallRecorder>();
        services.AddSingleton(LeafRunner);
        services.TryAddSingleton<IWorkflowRunMetrics, WorkflowRunMetrics>();
        services.AddSingleton<IMachineProgramSource>(provider => new WorkflowRunProgramSource(
            provider.GetRequiredService<IWorkflowRunScopeFactory>(),
            provider.GetRequiredService<WorkflowPrograms>(),
            provider.GetRequiredService<WorkflowRunScripting>(),
            provider.GetRequiredService<IWorkflowBlocks>(),
            provider.GetRequiredService<TimeProvider>(),
            TimeSpan.FromSeconds(
                provider.GetRequiredService<IOptions<WorkflowOptions>>().Value.Engine.RefusedReplayGiveUpAfterSeconds)));
        services.AddSingleton(provider => new InterruptedRunHold(
            provider.GetRequiredService<IBackendReplicas>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<TimeProvider>(),
            TimeProvider.System,
            provider.GetRequiredService<ILogger<InterruptedRunHold>>()));
        services.AddSingleton<DevicePropertyWaits>();
        services.AddSingleton<HelperValueWaits>();
        services.AddSingleton<WorkflowRunWaitSources>();
        services.AddBackendSiloService<WorkflowRunWaitSources>();
        services.AddSingleton<WorkflowRunKernels>();
        services.AddSingleton<IWorkflowRunKernels>(provider => provider.GetRequiredService<WorkflowRunKernels>());
        services.AddBackendSiloService<IWorkflowRunKernels>();
        services.AddBackendSiloService<IMachineRunStore>();
        services.AddOptions<WorkflowRunGrainOptions>();
        services.AddSingleton<WorkflowRunCalls>();
        services.AddBackendSiloService<WorkflowRunCalls>();
        services.AddBackendSiloExtension(silo => silo.AddWorkflowRunGrain());
        return services;
    }

    private static MachineLeafRunner LeafRunner(IServiceProvider provider) => new(
        provider.GetRequiredService<IWorkflowBlocks>(),
        provider.GetRequiredService<ILoggerFactory>(),
        provider.GetRequiredService<IHelperResolver>(),
        provider.GetWorkflowExecutorOptions(),
        TimeSpan.FromSeconds(provider.GetRequiredService<IOptions<WorkflowOptions>>().Value.WaitPollIntervalSeconds),
        provider.GetRequiredService<IWorkflowBlockSandbox>(),
        provider.GetRequiredService<CompilationOptions>());

    public static ISiloBuilder AddWorkflowRunGrain(this ISiloBuilder silo)
    {
        silo.AddWorkflowRunStop();
        silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>, WorkflowRunBootSweep>();
        return silo;
    }
}
