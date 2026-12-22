#pragma warning disable RWMACHINE001
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;
using LibraryEngineOptions = ReeveWorkflow.EntityFrameworkCore.WorkflowEngineOptions;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunKernels
{
    private readonly IMachineRunStore store;
    private readonly ILogger<WorkflowRunObserver> observerLogger;
    private readonly IServiceScopeFactory scopes;
    private readonly IMachineProgramSource programs;
    private readonly MachineLeafRunner runner;
    private readonly TimeSpan giveUp;
    private readonly int imageWarningBytes;

    public WorkflowRunKernels(
        IMachineRunStore store,
        IWorkflowBlocks blocks,
        ILoggerFactory loggers,
        IHelperResolver helpers,
        LibraryEngineOptions engine,
        WorkflowHostDefaultsOptions defaults,
        IWorkflowBlockSandbox sandbox,
        CompilationOptions compilation,
        TimeProvider clock,
        IOptions<WorkflowOptions> options,
        IServiceScopeFactory scopes,
        WorkflowRunEligibility eligibility,
        IMachineProgramSource programs)
    {
        this.store = store;
        this.scopes = scopes;
        this.programs = programs;
        Eligibility = eligibility;
        Clock = clock;
        observerLogger = loggers.CreateLogger<WorkflowRunObserver>();
        giveUp = TimeSpan.FromSeconds(options.Value.Engine.RefusedReplayGiveUpAfterSeconds);
        imageWarningBytes = options.Value.Engine.RunImageWarningBytes;
        runner = new MachineLeafRunner(
            blocks,
            loggers,
            helpers,
            WalkOptions(engine, defaults, clock),
            TimeSpan.FromSeconds(options.Value.WaitPollIntervalSeconds),
            sandbox,
            compilation);
    }

    public WorkflowRunEligibility Eligibility { get; }

    public TimeProvider Clock { get; }

    public WorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval)
    {
        var observer = new WorkflowRunObserver(imageWarningBytes, observerLogger);
        var leaves = new WorkflowRunLeafHost(runner, scopes);
        var kernel = new MachineRunKernel(
            executionId,
            new MachineRunKernelServices(
                store, runner, leaves, schedule, Eligibility, programs, observer,
                new MachineKernelOptions { RetryInterval = retryInterval, BlockUnavailableGiveUp = giveUp }));
        return new WorkflowRunKernel(kernel, observer, leaves);
    }

    private static WorkflowGraphExecutorOptions WalkOptions(
        LibraryEngineOptions engine, WorkflowHostDefaultsOptions defaults, TimeProvider clock) =>
        WorkflowGraphExecutorOptions.For(new WorkflowEngineSettings
        {
            TraceMode = engine.TraceMode,
            MaxPayloadValueBytes = engine.MaxPayloadValueBytes,
            MaxRecordedSteps = engine.MaxRecordedSteps,
            TimeZone = defaults.TimeZone,
            ResolveTimeZone = defaults.ResolveTimeZoneAsync,
            ExpressionNamespaces = ReeveExpressionNamespaces.All,
            DurableSleepBlockTypeIds = [.. defaults.DurableSleepBlockTypeIds],
            RetryOnlyIdempotentBlocks = engine.RetryOnlyIdempotentBlocks,
            DefaultContainerTimeoutSeconds = engine.DefaultContainerTimeoutSeconds,
            ParkSleepWhenAtLeast = engine.DurableSleep.ParkWhenAtLeast,
            MaxCheckpointBytes = engine.MaxCheckpointBytes,
            MaxNodeOutputBytes = engine.MaxNodeOutputBytes,
            RunStateWriteMode = engine.RunStateWriteMode,
            TimeProvider = clock,
        });
}

internal sealed class WorkflowRunKernel(MachineRunKernel kernel, WorkflowRunObserver observer, WorkflowRunLeafHost leaves) : IAsyncDisposable
{
    public MachineRunKernel Kernel { get; } = kernel;

    public WorkflowRunObserver Observer { get; } = observer;

    public ValueTask DisposeAsync()
    {
        Kernel.Dispose();
        return leaves.DisposeAsync();
    }
}
