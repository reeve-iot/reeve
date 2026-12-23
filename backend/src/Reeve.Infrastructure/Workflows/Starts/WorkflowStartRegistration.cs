#pragma warning disable RWMACHINE001

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Starts;

internal static class WorkflowStartRegistration
{
    public static IServiceCollection AddWorkflowStarts(this IServiceCollection services)
    {
        services.AddSingleton<WorkflowStartGuards>();
        services.AddSingleton<WorkflowStartRefusalRecorder>();
        services.AddSingleton<WorkflowStartCompiler>();
        services.AddSingleton(Admitter);
        services.AddSingleton<IWorkflowStarts, WorkflowStarts>();
        services.AddSingleton<IWorkflowCalls, WorkflowCalls>();
        services.AddSingleton<IManualWorkflowRuns, ManualWorkflowRuns>();
        services.AddSingleton<IScriptWorkflowStarter, FrontDoorScriptStarter>();
        return services;
    }

    private static WorkflowStartAdmitter Admitter(IServiceProvider provider) => new(
        provider.GetRequiredService<WorkflowStartGuards>(),
        provider.GetRequiredService<WorkflowStartRefusalRecorder>(),
        provider.GetRequiredService<MachineLeafRunner>(),
        provider.GetRequiredService<IWorkflowBlocks>(),
        provider.GetWorkflowExecutorOptions(),
        provider.GetRequiredService<IMachineRunStore>(),
        provider.GetRequiredService<IOptions<WorkflowOptions>>(),
        provider.GetRequiredService<TimeProvider>(),
        provider.GetRequiredService<ILogger<WorkflowStartAdmitter>>());
}
