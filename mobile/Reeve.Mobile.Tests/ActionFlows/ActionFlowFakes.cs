using System.ComponentModel;
using Microsoft.Extensions.Time.Testing;
using Reeve.Contracts;
using Reeve.Mobile.Core.Services.ActionFlows;
using Reeve.Mobile.Core.ViewModels;

namespace Reeve.Mobile.Tests;

internal sealed class FakeActionFlowApiClient : IActionFlowApiClient
{
    public Func<Task<IReadOnlyList<PluginInstanceResponse>>> InstancesHandler { get; set; } =
        () => Task.FromResult<IReadOnlyList<PluginInstanceResponse>>([]);

    public Func<Guid, string, Task<ConfigFlowStartResponse>> StartHandler { get; set; } =
        (_, _) => throw new InvalidOperationException("start not scripted");

    public Func<string, string, IReadOnlyDictionary<string, object?>, Task<ConfigFlowSubmitResponse>> SubmitHandler { get; set; } =
        (_, _, _) => throw new InvalidOperationException("submit not scripted");

    public List<(Guid InstanceId, string ActionId)> Starts { get; } = [];

    public List<(string FlowId, string StepId, IReadOnlyDictionary<string, object?> Answers)> Submits { get; } = [];

    public List<string> Aborts { get; } = [];

    private readonly SemaphoreSlim submitted = new(0);

    public Task<IReadOnlyList<PluginInstanceResponse>> GetInstancesAsync(CancellationToken ct = default) => InstancesHandler();

    public Task<ConfigFlowStartResponse> StartAsync(Guid instanceId, string actionId, CancellationToken ct = default)
    {
        Starts.Add((instanceId, actionId));
        return StartHandler(instanceId, actionId);
    }

    public async Task<ConfigFlowSubmitResponse> SubmitAsync(
        string flowId, string stepId, IReadOnlyDictionary<string, object?> answers, CancellationToken ct = default)
    {
        Submits.Add((flowId, stepId, answers));
        try
        {
            return await SubmitHandler(flowId, stepId, answers);
        }
        finally
        {
            submitted.Release();
        }
    }

    public Task AbortAsync(string flowId, CancellationToken ct = default)
    {
        Aborts.Add(flowId);
        return Task.CompletedTask;
    }

    public async Task WaitForSubmitsAsync(int count)
    {
        while (Submits.Count < count)
        {
            await submitted.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}

internal sealed class ScriptedFulfiller(string kind) : IClientValueFulfiller
{
    public Queue<ClientValueOutcome> Outcomes { get; } = new();

    public List<ClientValueRequest> Requests { get; } = [];

    public string Kind => kind;

    public string? WaitingText => null;

    public Task<ClientValueOutcome> FulfilAsync(ClientValueRequest request, IClientValueChooser chooser, CancellationToken ct)
    {
        Requests.Add(request);
        return Task.FromResult(Outcomes.Dequeue());
    }
}

internal sealed class ScriptedChooser : IClientValueChooser
{
    public int? PickIndex { get; set; } = 0;

    public bool ConfirmAnswer { get; set; } = true;

    public List<(string Title, string Message, IReadOnlyList<ClientValueChoice> Choices)> Picks { get; } = [];

    public List<(string Title, string Message, string Accept, string Cancel)> Confirms { get; } = [];

    public Task<int?> PickAsync(string title, string message, IReadOnlyList<ClientValueChoice> choices, CancellationToken ct)
    {
        Picks.Add((title, message, choices));
        return Task.FromResult(PickIndex);
    }

    public Task<bool> ConfirmAsync(string title, string message, string accept, string cancel, CancellationToken ct)
    {
        Confirms.Add((title, message, accept, cancel));
        return Task.FromResult(ConfirmAnswer);
    }
}

internal static class ActionFlowTestData
{
    public const string Kind = "thread.active-operational-dataset";

    public static ConfigFlowStepDto Step(string id, string mode, string title = "Step", string? description = null) =>
        new() { Id = id, Title = title, Mode = mode, Description = description };

    public static ConfigFlowStepDto ClientValueStep(string id = "s1", string kind = Kind, IReadOnlyDictionary<string, string>? hints = null) =>
        new() { Id = id, Title = "Use this phone's network", Mode = "ClientValue", ClientValueKind = kind, ClientValueHints = hints ?? new Dictionary<string, string>() };

    public static ConfigFlowSubmitResponse Done(IReadOnlyDictionary<string, object?>? result = null) =>
        new() { Done = true, ActionResult = result };

    public static PluginInstanceResponse Instance(
        string name, bool enabled, params PluginInstanceActionDescriptor[] actions) =>
        new(Guid.NewGuid(), "type", "Type", name, enabled, "Healthy", null, null, DateTimeOffset.UnixEpoch,
            new Dictionary<string, string>(), InstanceActions: actions);

    public static PluginInstanceActionDescriptor Flow(string id, string label, string? capability) =>
        new(PluginInstanceActionKind.Flow, label, [], id) { RequiredClientCapability = capability };

    public static ActionFlowEntry Entry(string actionId = "phone") =>
        new(Guid.NewGuid(), "Matter", actionId, "Use this phone's Thread network", Kind);

    public static async Task WhenAsync(ActionFlowRunnerViewModel vm, ActionFlowPhase phase)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, PropertyChangedEventArgs args)
        {
            if (vm.Phase == phase)
            {
                reached.TrySetResult();
            }
        }

        vm.PropertyChanged += Check;
        try
        {
            if (vm.Phase != phase)
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            vm.PropertyChanged -= Check;
        }
    }

    public static async Task WhenNoticeAsync(ActionFlowRunnerViewModel vm, string notice)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, PropertyChangedEventArgs args)
        {
            if (vm.Notice == notice)
            {
                reached.TrySetResult();
            }
        }

        vm.PropertyChanged += Check;
        try
        {
            if (vm.Notice != notice)
            {
                await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            vm.PropertyChanged -= Check;
        }
    }

    public static async Task ContinueUntilSubmittedAsync(
        ActionFlowRunnerViewModel vm, FakeActionFlowApiClient api, int count)
    {
        while (api.Submits.Count < count)
        {
            vm.ContinueCommand.Execute(null);
            await Task.Yield();
        }
    }
}

internal sealed class ObservedClock : FakeTimeProvider
{
    private readonly SemaphoreSlim armed = new(0);
    private int count;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Increment(ref count);
        armed.Release();
        return timer;
    }

    public async Task WaitForTimersAsync(int total)
    {
        while (Volatile.Read(ref count) < total)
        {
            await armed.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
