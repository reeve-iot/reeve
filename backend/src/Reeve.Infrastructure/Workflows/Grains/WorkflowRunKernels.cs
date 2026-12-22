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

internal interface IWorkflowRunKernels
{
    bool HostEligible { get; }

    TimeProvider Clock { get; }

    IWorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval);
}

internal interface IWorkflowRunKernel : IAsyncDisposable
{
    Guid? WorkflowId { get; }

    Task<MachineRunActivation> ActivateAsync(CancellationToken cancellationToken);

    Task<MachineRunStep> StepAsync(CancellationToken hostStop);

    MachineRunSignal Wake();

    MachineRunSignal Deliver(MachineRunDelivery delivery);

    MachineRunSignal Cancel();
}

internal sealed class WorkflowRunKernels : IWorkflowRunKernels
{
    private readonly IMachineRunStore store;
    private readonly ILogger<WorkflowRunObserver> observerLogger;
    private readonly IServiceScopeFactory scopes;
    private readonly IMachineProgramSource programs;
    private readonly MachineLeafRunner runner;
    private readonly TimeSpan giveUp;
    private readonly WorkflowRunEligibility eligibility;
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
        this.eligibility = eligibility;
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

    public bool HostEligible => eligibility.HostEligible;

    public TimeProvider Clock { get; }

    public IWorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval)
    {
        var observer = new WorkflowRunObserver(imageWarningBytes, observerLogger);
        var leaves = new WorkflowRunLeafHost(runner, scopes);
        var kernel = new MachineRunKernel(
            executionId,
            new MachineRunKernelServices(
                store, runner, leaves, schedule, eligibility, programs, observer,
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

internal sealed class WorkflowRunKernel(MachineRunKernel kernel, WorkflowRunObserver observer, WorkflowRunLeafHost leaves) : IWorkflowRunKernel
{
    public Guid? WorkflowId => observer.WorkflowId;

    public Task<MachineRunActivation> ActivateAsync(CancellationToken cancellationToken) => kernel.ActivateAsync(cancellationToken);

    public Task<MachineRunStep> StepAsync(CancellationToken hostStop) => kernel.StepAsync(hostStop);

    public MachineRunSignal Wake() => kernel.Wake();

    public MachineRunSignal Deliver(MachineRunDelivery delivery) => kernel.Deliver(delivery);

    public MachineRunSignal Cancel() => kernel.Cancel();

    public ValueTask DisposeAsync()
    {
        kernel.Dispose();
        return leaves.DisposeAsync();
    }
}
