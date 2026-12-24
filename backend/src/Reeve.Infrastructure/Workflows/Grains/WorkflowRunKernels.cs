using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Configuration;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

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

    MachineRunSignal BeginDebug(IReadOnlyList<string> breakpointNodeIds, WorkflowRunDebugger debugger);

    MachineRunSignal SetBreakpoints(IReadOnlyList<string> breakpointNodeIds);

    (MachineDebugCommandResult Result, MachineRunSignal Signal) Command(MachineDebugCommand command);
}

internal sealed class WorkflowRunKernels : IWorkflowRunKernels
{
    private readonly IMachineRunStore store;
    private readonly ILogger<WorkflowRunObserver> observerLogger;
    private readonly IWorkflowExecutionNotifier notifier;
    private readonly IServiceScopeFactory scopes;
    private readonly IMachineProgramSource programs;
    private readonly WorkflowRunScripting scripting;
    private readonly InterruptedRunHold hold;
    private readonly IWorkflowRunMetrics metrics;
    private readonly MachineLeafRunner runner;
    private readonly TimeSpan giveUp;
    private readonly WorkflowRunEligibility eligibility;
    private readonly int imageWarningBytes;
    private readonly MachineDebugOptions debugging;

    public WorkflowRunKernels(
        IMachineRunStore store,
        MachineLeafRunner runner,
        ILoggerFactory loggers,
        TimeProvider clock,
        IOptions<WorkflowOptions> options,
        IServiceScopeFactory scopes,
        WorkflowRunEligibility eligibility,
        IMachineProgramSource programs,
        WorkflowRunScripting scripting,
        IWorkflowRunMetrics metrics,
        IWorkflowExecutionNotifier notifier,
        IOptions<DebugOptions> debugOptions,
        InterruptedRunHold hold)
    {
        this.hold = hold;
        this.notifier = notifier;
        this.store = store;
        this.scopes = scopes;
        this.programs = programs;
        this.scripting = scripting;
        this.metrics = metrics;
        this.eligibility = eligibility;
        Clock = clock;
        observerLogger = loggers.CreateLogger<WorkflowRunObserver>();
        giveUp = TimeSpan.FromSeconds(options.Value.Engine.RefusedReplayGiveUpAfterSeconds);
        imageWarningBytes = options.Value.Engine.RunImageWarningBytes;
        this.runner = runner;
        debugging = new MachineDebugOptions { OrphanTimeout = TimeSpan.FromSeconds(debugOptions.Value.OrphanedSessionTimeoutSeconds) };
    }

    public bool HostEligible => eligibility.HostEligible;

    public TimeProvider Clock { get; }

    public IWorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval)
    {
        var execution = new WorkflowRunExecutionCount(metrics);
        var httpCalls = new WorkflowRunHttpCalls(executionId);
        var observer = new WorkflowRunObserver(imageWarningBytes, execution, metrics, notifier, observerLogger, httpCalls);
        var leaves = new WorkflowRunLeafHost(runner, scopes, scripting, execution, hold, httpCalls);
        var kernel = new MachineRunKernel(
            executionId,
            new MachineRunKernelServices(
                httpCalls.Storing(store), runner, leaves, schedule, eligibility, programs, observer,
                new MachineKernelOptions { RetryInterval = retryInterval, BlockUnavailableGiveUp = giveUp }));
        return new WorkflowRunKernel(kernel, observer, leaves, execution, debugging);
    }
}

internal sealed class WorkflowRunKernel(
    MachineRunKernel kernel, WorkflowRunObserver observer, WorkflowRunLeafHost leaves, WorkflowRunExecutionCount execution,
    MachineDebugOptions debugging) : IWorkflowRunKernel
{
    public Guid? WorkflowId => observer.WorkflowId;

    public Task<MachineRunActivation> ActivateAsync(CancellationToken cancellationToken) => kernel.ActivateAsync(cancellationToken);

    public Task<MachineRunStep> StepAsync(CancellationToken hostStop) => kernel.StepAsync(hostStop);

    public MachineRunSignal Wake() => kernel.Wake();

    public MachineRunSignal Deliver(MachineRunDelivery delivery) => kernel.Deliver(delivery);

    public MachineRunSignal Cancel() => kernel.Cancel();

    public MachineRunSignal BeginDebug(IReadOnlyList<string> breakpointNodeIds, WorkflowRunDebugger debugger)
    {
        observer.Debugger = debugger;
        return kernel.BeginDebug(breakpointNodeIds, debugging);
    }

    public MachineRunSignal SetBreakpoints(IReadOnlyList<string> breakpointNodeIds) => kernel.SetBreakpoints(breakpointNodeIds);

    public (MachineDebugCommandResult Result, MachineRunSignal Signal) Command(MachineDebugCommand command) => kernel.Command(command);

    public ValueTask DisposeAsync()
    {
        kernel.Dispose();
        execution.Close();
        return leaves.DisposeAsync();
    }
}
