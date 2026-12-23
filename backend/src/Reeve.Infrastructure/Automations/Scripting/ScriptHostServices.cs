#pragma warning disable RWMACHINE001
using System.Collections.Immutable;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Helpers;
using Reeve.Application.Household;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Egress;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Devices;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using WorkflowStartRefusedException = Reeve.PluginAbstractions.WorkflowStartRefusedException;
using IDeviceService = Reeve.Application.Devices.IDeviceService;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.Automations.Scripting;

internal sealed class ScriptHostServices : IScriptHostServices
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder? _httpCallRecorder;

    public ScriptHostServices(
        Guid ownerUserId,
        Guid executionId,
        ILogger logger,
        IServiceScopeFactory scopeFactory,
        IHttpClientFactory httpClientFactory,
        Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder? httpCallRecorder = null,
        CancellationToken cancellationToken = default)
    {
        OwnerUserId = ownerUserId;
        ExecutionId = executionId;
        Logger = logger;
        CancellationToken = cancellationToken;
        _scopeFactory = scopeFactory;
        _httpClientFactory = httpClientFactory;
        _httpCallRecorder = httpCallRecorder;
    }

    public Guid OwnerUserId { get; }

    public Guid ExecutionId { get; }

    public ILogger Logger { get; }

    public CancellationToken CancellationToken { get; }

    private TimeProvider? _time;

    public TimeProvider Time
    {
        get
        {
            if (_time is not null) return _time;
            using var scope = _scopeFactory.CreateScope();
            _time = new SystemClockTimeProvider(scope.ServiceProvider.GetRequiredService<ISystemClock>());
            return _time;
        }
    }

    private sealed class SystemClockTimeProvider(ISystemClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.UtcNow;
    }

    public HttpClient CreateHttpClient(ScriptHttpClientOptions? options = null)
    {
        options ??= new ScriptHttpClientOptions();
        var clientName = options.GuardEgress
            ? PluginHttpClientNames.GuardedEgress
            : string.Empty;
        HttpClient client;
        if (_httpCallRecorder is not null)
        {
            var primary = _httpClientFactory.CreateClient(clientName);
            Reeve.Infrastructure.Security.IBlockedEgressRecorder? blockedEgress;
            Reeve.Infrastructure.Security.OpenEgressAlerts openAlerts;
            using (var scope = _scopeFactory.CreateScope())
            {
                blockedEgress = scope.ServiceProvider.GetService<Reeve.Infrastructure.Security.IBlockedEgressRecorder>();
                openAlerts = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Security.OpenEgressAlerts>();
            }
            var sink = new Reeve.Infrastructure.Plugins.WorkflowHttpCallSink(
                _httpCallRecorder, nodeId: $"script:{ExecutionId:N}", blockTypeId: WorkflowScriptingSwitch.ScriptBlockTypeId, openAlerts,
                blockedEgress: blockedEgress, subsystem: "core:script",
                workflowExecutionId: ExecutionId, actorUserId: OwnerUserId);
            var logging = new Reeve.Infrastructure.Plugins.LoggingHttpHandler(
                sink, Reeve.Egress.HttpCallPathPolicy.Verbatim)
            { InnerHandler = new Reeve.Infrastructure.Plugins.ClientBridgeHandler(primary) };
            client = new HttpClient(logging);
        }
        else
        {
            client = _httpClientFactory.CreateClient(clientName);
        }
        if (options.Timeout is { } timeout)
            client.Timeout = timeout;
        return client;
    }

    public Task<Reeve.Contracts.Devices.DeviceCommandResult> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IDeviceService, Reeve.Contracts.Devices.DeviceCommandResult>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.SendCanonicalCommandAsync(OwnerUserId, deviceId, command, ct)), cancellationToken);

    public Task<Reeve.Contracts.Devices.DeviceCommandResult> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IDeviceService, Reeve.Contracts.Devices.DeviceCommandResult>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.SetRawPropertiesAsync(OwnerUserId, deviceId, properties, ct)), cancellationToken);

    public Task<Reeve.Contracts.Devices.DeviceDetail> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IDeviceService, Reeve.Contracts.Devices.DeviceDetail>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.GetTypedDeviceAsync(OwnerUserId, deviceId, ct)), cancellationToken);

    public Task<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
        WithScopedAsync<IDeviceService, IReadOnlyCollection<Reeve.Contracts.Devices.DeviceSummary>>(async (svc, _, ct) => (await svc.GetTypedDevicesAsync(OwnerUserId, ct)).ToRecords(), cancellationToken);

    public Task<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceDetail>> GetDevicesAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IDeviceService, IReadOnlyCollection<Reeve.Contracts.Devices.DeviceDetail>>(async (svc, _, ct) => (await svc.GetTypedDevicesBulkAsync(OwnerUserId, deviceIds, ct)).ToRecords(), cancellationToken);

    public Task<Reeve.Contracts.Devices.DeviceHistory> GetDeviceHistoryAsync(Guid deviceId, Reeve.Contracts.Devices.DeviceHistoryFilter query, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IDeviceService, Reeve.Contracts.Devices.DeviceHistory>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.GetDeviceHistoryAsync(OwnerUserId, deviceId, PluginFacadeRecordMapper.ToDto(query), ct)), cancellationToken);

    public Task<Reeve.Contracts.Scenes.SceneActivation> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) =>
        WithScopedAsync<Application.Scenes.ISceneService, Reeve.Contracts.Scenes.SceneActivation>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.ActivateSceneAsync(OwnerUserId, sceneId, ct)), cancellationToken);

    public Task<IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>> GetScenesAsync(CancellationToken cancellationToken = default) =>
        WithScopedAsync<Application.Scenes.ISceneService, IReadOnlyCollection<Reeve.Contracts.Scenes.SceneSummary>>(async (svc, _, ct) => (await svc.GetScenesAsync(OwnerUserId, ct)).ToRecords(), cancellationToken);

    public Task<Reeve.Contracts.Scenes.SceneDetail> GetSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) =>
        WithScopedAsync<Application.Scenes.ISceneService, Reeve.Contracts.Scenes.SceneDetail>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.GetSceneAsync(OwnerUserId, sceneId, ct)), cancellationToken);

    public Task<IReadOnlyCollection<WorkflowSummaryResponse>> ListWorkflowsAsync(CancellationToken cancellationToken = default) =>
        WithScopedAsync<IWorkflowService, IReadOnlyCollection<WorkflowSummaryResponse>>((svc, _, ct) => svc.GetWorkflowsAsync(OwnerUserId, ct), cancellationToken);

    public Task<WorkflowResponse> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IWorkflowService, WorkflowResponse>((svc, _, ct) => svc.GetWorkflowAsync(OwnerUserId, workflowId, ct), cancellationToken);

    private static readonly AsyncLocal<ImmutableStack<Guid>> _triggerChain = new();

    private const int MaxTriggerDepth = 10;

    internal static ImmutableStack<Guid> CurrentTriggerChain => _triggerChain.Value ?? ImmutableStack<Guid>.Empty;

    internal static ImmutableStack<Guid> TriggerChainOf(WorkflowBlockContext context) =>
        context.StartChain is { } chain ? ImmutableStack.CreateRange(chain) : CurrentTriggerChain;

    internal static async Task<TResult> WithTriggerChainAsync<TResult>(ImmutableStack<Guid> chain, Func<Task<TResult>> body)
    {
        _triggerChain.Value = chain;
        return await body().ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, object?>> TriggerWorkflowAsync(Guid workflowId, IReadOnlyDictionary<string, object?>? inputs = null, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken == default ? CancellationToken : cancellationToken;

        await WithScopedAsync<IWorkflowService, object?>(async (svc, _, innerCt) =>
        {
            try
            {
                await svc.GetWorkflowAsync(OwnerUserId, workflowId, innerCt);
            }
            catch (WorkflowNotFoundException ex)
            {
                throw new InvalidOperationException(
                    $"Cannot trigger workflow '{workflowId}': it does not exist or is not owned by the current workflow's owner.", ex);
            }

            return null;
        }, ct);

        var chain = CurrentTriggerChain;
        if (chain.Contains(workflowId))
            throw new InvalidOperationException(
                $"Workflow trigger cycle detected: workflow '{workflowId}' is already running on this trigger chain.");
        if (chain.Count() >= MaxTriggerDepth)
            throw new InvalidOperationException(
                $"Workflow trigger chain exceeded the maximum depth of {MaxTriggerDepth}. Possible runaway recursion.");

        _triggerChain.Value = chain.Push(workflowId);
        try
        {
            var answer = await StartAsync(workflowId, inputs, [.. chain.Push(workflowId).Reverse()], ct);
            return answer switch
            {
                WorkflowStartAnswer.Parked parked => throw new WorkflowParkedException(workflowId, parked.ExecutionId),
                WorkflowStartAnswer.Returned returned => returned.Outputs,
                WorkflowStartAnswer.Refused refused => throw RefusalTheScriptCanName(refused.Refusal),
                _ => throw new InvalidOperationException($"Unknown start answer {answer.GetType().Name}."),
            };
        }
        finally
        {
            _triggerChain.Value = chain;
        }
    }

    private static readonly WorkflowStartRefusalLog Starts = new();

    private async Task<WorkflowStartAnswer> StartAsync(
        Guid workflowId, IReadOnlyDictionary<string, object?>? inputs, IReadOnlyList<Guid> startChain, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<IScriptWorkflowStarter>() is { } starter)
        {
            return await starter.StartAsync(
                new ScriptWorkflowStart(workflowId, inputs, ExecutionId, startChain), Logger, cancellationToken);
        }

        var start = new WorkflowStart(workflowId)
        {
            Inputs = inputs,
            ParentExecutionId = ExecutionId,
        };
        var answer = await Starts.StartAsync(
            scope.ServiceProvider.GetRequiredService<IWorkflowEngine>(), Logger, start, cancellationToken);
        return answer is WorkflowStartAnswer.Returned && start.Outcome.Parked
            ? new WorkflowStartAnswer.Parked(start.Outcome.ExecutionLogId)
            : answer;
    }

    private static WorkflowStartRefusedException RefusalTheScriptCanName(WorkflowStartRefusal refusal) =>
        refusal.Exception switch
        {
            WorkflowDoesNotCompileException refused => new WorkflowVersionRefusedException(
                refusal.WorkflowId, refusal.Reason, RunRefusalNames(refused.WorkflowId), RunRefusalNames(refused.WorkflowVersionId),
                CompilationDiagnosticResponses.From(refused.Diagnostics).ToRecords(), refused.Message, refused),
            WorkflowCompilationUnansweredException unanswered => new WorkflowVersionRefusedException(
                refusal.WorkflowId, refusal.Reason, RunRefusalNames(unanswered.WorkflowId),
                RunRefusalNames(unanswered.WorkflowVersionId), [], unanswered.Message, unanswered),
            _ => new WorkflowStartRefusedException(refusal.WorkflowId, refusal.Reason, refusal.Exception.Message, refusal.Exception),
        };

    private static Guid RunRefusalNames(Guid? id) =>
        id ?? throw new InvalidOperationException("A run's start refusal named no workflow or version.");

    public Task<ScriptHelperValue?> GetHelperValueAsync(Guid helperId, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IHelperService, ScriptHelperValue?>(async (svc, _, ct) =>
        {
            var dto = await svc.GetAsync(helperId, ct);
            return dto is null ? null : Project(dto);
        }, cancellationToken);

    public Task<IReadOnlyList<ScriptHelperValue>> ListHelpersAsync(Guid? attachedToLogicalDeviceId = null, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IHelperService, IReadOnlyList<ScriptHelperValue>>(async (svc, _, ct) =>
        {
            var dtos = await svc.ListAsync(attachedToLogicalDeviceId, ct);
            return dtos.Select(Project).ToArray();
        }, cancellationToken);

    public Task SetHelperValueAsync(Guid helperId, string valueJson, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IHelperService, object?>(async (svc, _, ct) =>
        {
            await svc.SetValueAsync(helperId, valueJson, ct);
            return null;
        }, cancellationToken);

    public Task IncrementHelperAsync(Guid helperId, long delta, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IHelperService, object?>(async (svc, _, ct) =>
        {
            await svc.IncrementAsync(helperId, delta, ct);
            return null;
        }, cancellationToken);

    private static ScriptHelperValue Project(HelperDto dto) => new()
    {
        Id = dto.Id,
        Name = dto.Name,
        Type = dto.Type,
        ValueJson = dto.ValueJson,
        AttachedToLogicalDeviceId = dto.AttachedToLogicalDeviceId,
    };

    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        WithScopedAsync<IAutomationNotificationService, object?>(async (svc, _, ct) =>
        {
            await svc.SendNotificationAsync(userId ?? OwnerUserId, title, message, level, cameraMedia: null, ct);
            return null;
        }, cancellationToken);

    public Task<IReadOnlyCollection<Reeve.Contracts.Household.Room>> ListRoomsAsync(CancellationToken cancellationToken = default) =>
        WithScopedAsync<IHouseholdService, IReadOnlyCollection<Reeve.Contracts.Household.Room>>(async (svc, _, ct) => (await svc.GetRoomsAsync(OwnerUserId, ct)).ToRecords(), cancellationToken);

    public Task<Reeve.Contracts.Household.Home> GetHomeInfoAsync(CancellationToken cancellationToken = default) =>
        WithScopedAsync<IHouseholdService, Reeve.Contracts.Household.Home>(async (svc, _, ct) => PluginFacadeRecordMapper.ToRecord(await svc.GetHomeAsync(OwnerUserId, ct)), cancellationToken);

    private async Task<TResult> WithScopedAsync<TService, TResult>(
        Func<TService, IServiceProvider, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken)
        where TService : notnull
    {
        var ct = cancellationToken == default ? CancellationToken : cancellationToken;
        using var scope = _scopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TService>();
        return await action(service, scope.ServiceProvider, ct);
    }
}
