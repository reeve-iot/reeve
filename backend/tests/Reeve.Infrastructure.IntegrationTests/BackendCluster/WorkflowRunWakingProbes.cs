using System.Collections.Concurrent;
using System.Text.Json;
using Reeve.Infrastructure.Workflows.Grains;
using Reeve.Infrastructure.Workflows.Waking;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

internal sealed class KernelTrace
{
    private readonly ConcurrentDictionary<Guid, int> steps = new();
    private readonly ConcurrentDictionary<Guid, int> deliveries = new();

    public int StepsOf(Guid id) => steps.GetValueOrDefault(id);

    public int DeliveriesOf(Guid id) => deliveries.GetValueOrDefault(id);

    public void Stepped(Guid id) => steps.AddOrUpdate(id, 1, (_, count) => count + 1);

    public void Delivered(Guid id) => deliveries.AddOrUpdate(id, 1, (_, count) => count + 1);
}

internal sealed class TracedKernels(IWorkflowRunKernels inner, KernelTrace trace) : IWorkflowRunKernels
{
    public bool HostEligible => inner.HostEligible;

    public TimeProvider Clock => inner.Clock;

    public IWorkflowRunKernel Open(Guid executionId, IMachineWakeScheduler schedule, TimeSpan retryInterval) =>
        new TracedKernel(executionId, inner.Open(executionId, schedule, retryInterval), trace);

    private sealed class TracedKernel(Guid executionId, IWorkflowRunKernel inner, KernelTrace trace) : IWorkflowRunKernel
    {
        public Guid? WorkflowId => inner.WorkflowId;

        public StoredRun? Latest => inner.Latest;

        public Task<MachineRunActivation> ActivateAsync(MachineRunSnapshot? granted, CancellationToken cancellationToken) =>
            inner.ActivateAsync(granted, cancellationToken);

        public async Task<MachineRunStep> StepAsync(CancellationToken hostStop)
        {
            var step = await inner.StepAsync(hostStop);
            trace.Stepped(executionId);
            return step;
        }

        public MachineRunSignal Wake() => inner.Wake();

        public MachineRunSignal Deliver(MachineRunDelivery delivery)
        {
            var signal = inner.Deliver(delivery);
            trace.Delivered(executionId);
            return signal;
        }

        public MachineRunSignal Cancel() => inner.Cancel();

        public MachineRunSignal BeginDebug(IReadOnlyList<string> breakpointNodeIds, WorkflowRunDebugger debugger) =>
            inner.BeginDebug(breakpointNodeIds, debugger);

        public MachineRunSignal SetBreakpoints(IReadOnlyList<string> breakpointNodeIds) => inner.SetBreakpoints(breakpointNodeIds);

        public (MachineDebugCommandResult Result, MachineRunSignal Signal) Command(MachineDebugCommand command) => inner.Command(command);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

internal sealed class PropertyWaitBlock(string typeId, string valueType, string property, LeafBoard board)
    : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    public const string NumberTypeId = "number-property-wait";

    public const string TokensTypeId = "tokens-property-wait";

    public const string BrightnessTypeId = "brightness-property-wait";

    public const string Temperature = "thermostat.currentTemperature";

    public const string Brightness = "light.brightness";

    public const string Rooms = "vacuum.rooms";

    public static readonly Guid Device = Guid.Parse("6f1c2d3e-4a5b-4c6d-8e9f-0a1b2c3d4e5f");

    public string BlockTypeId => typeId;

    public string DisplayName => typeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public bool CanSuspend => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new(CheckedWaitBlock.Predicate, CheckedWaitBlock.Predicate, PortValueType.OfDeclaration("Expression<Boolean>"), false)
        {
            ScopeVariables = [new ExpressionScopeVariable("value", valueType)],
        },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        Task.FromResult(WorkflowLeafAnswer.Wait(new WorkflowWaitTrigger(
            [Device.ToString("D"), $"{Device:D}/{property}"], new WorkflowWaitCheck(CheckedWaitBlock.Predicate), null, null)));

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context)
    {
        board.Resume(outcome);
        return new Dictionary<string, object?>();
    }
}

internal sealed class HelperWaitBlock(IReadOnlyList<Guid> helpers, Func<Task> beforeParking)
    : IWorkflowBlockFactory, IWorkflowBlockPlugin, IWorkflowLeafWaits, IWorkflowResumedOutputs
{
    public const string TypeId = "helper-wait";

    public string BlockTypeId => TypeId;

    public string DisplayName => TypeId;

    public string Description => "";

    public string Category => "Actions";

    public bool IsIdempotent => true;

    public bool CanSuspend => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new(CheckedWaitBlock.Predicate, CheckedWaitBlock.Predicate, PortValueType.OfDeclaration("Expression<Boolean>"), false),
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IWorkflowBlockPlugin Create() => this;

    public async Task<WorkflowLeafAnswer> ExecuteOrWaitAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        await beforeParking();
        return WorkflowLeafAnswer.Wait(new WorkflowWaitTrigger(
            [.. helpers.Select(HelperWaitKey.Of)], new WorkflowWaitCheck(CheckedWaitBlock.Predicate), null, null));
    }

    public Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public IReadOnlyDictionary<string, object?> ResumedOutputs(JsonElement outcome, WorkflowBlockContext context) =>
        new Dictionary<string, object?>();
}
