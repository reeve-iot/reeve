using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Automations;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Household;
using Reeve.Contracts.Scenes;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Types;

internal sealed class PoolScriptHostServices(PoolTypeScope scope, BlockExecuteRequest request, CancellationToken cancellationToken) : IScriptHostServices
{
    private static readonly PoolScriptJson Json = PoolScriptJson.Default;

    public Guid OwnerUserId => request.UserId;

    public Guid ExecutionId => request.ExecutionId;

    public ILogger Logger => scope.HostServices.Logger;

    public CancellationToken CancellationToken => cancellationToken;

    public TimeProvider Time { get; } = new PoolHostClock(request.HostTime, scope.HostServices.TimeProvider);

    private Guid SubjectId => scope.SubjectId;

    public HttpClient CreateHttpClient(ScriptHttpClientOptions? options = null)
    {
        var egress = scope.HostServices.TryGet<IHttpEgress>()
            ?? throw new InvalidOperationException(
                $"The plugin type is not granted outbound HTTP ({PluginPermissions.HttpOutbound}), so a script in its pool has no HTTP client.");
        return egress.CreateHttpClient(new PluginHttpClientOptions { Timeout = options?.Timeout });
    }

    public async Task<DeviceCommandResult> ControlDeviceAsync(Guid deviceId, CanonicalDeviceCommandRequest command, CancellationToken cancellationToken = default) =>
        Read<DeviceCommandResult>(
            await ValueAsync(ScriptHostTargets.DevicesControl, new ScriptDeviceCommandRequest(SubjectId, deviceId, PoolContractJson.ToElement(command)), Json.ScriptDeviceCommandRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.DevicesControl);

    public async Task<DeviceCommandResult> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken cancellationToken = default) =>
        Read<DeviceCommandResult>(
            await ValueAsync(ScriptHostTargets.DevicesRawProperties, new ScriptRawPropertiesRequest(SubjectId, deviceId, properties), Json.ScriptRawPropertiesRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.DevicesRawProperties);

    public async Task<DeviceDetail> GetDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default) =>
        PoolDeviceReadAccess.WithClrValues(Read<DeviceDetail>(
            await ValueAsync(ScriptHostTargets.DevicesGet, new ScriptIdRequest(SubjectId, deviceId), Json.ScriptIdRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.DevicesGet));

    public async Task<IReadOnlyCollection<DeviceSummary>> ListDevicesAsync(CancellationToken cancellationToken = default) =>
        Read<IReadOnlyCollection<DeviceSummary>>(
            await ValueAsync(ScriptHostTargets.DevicesList, new ScriptSubjectRequest(SubjectId), Json.ScriptSubjectRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.DevicesList).Select(PoolDeviceReadAccess.WithClrValues).ToList();

    public async Task<IReadOnlyCollection<DeviceDetail>> GetDevicesAsync(IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken = default) =>
        Read<IReadOnlyCollection<DeviceDetail>>(
            await ValueAsync(ScriptHostTargets.DevicesMany, new ScriptDevicesRequest(SubjectId, deviceIds.ToList()), Json.ScriptDevicesRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.DevicesMany).Select(PoolDeviceReadAccess.WithClrValues).ToList();

    public async Task<DeviceHistory> GetDeviceHistoryAsync(Guid deviceId, DeviceHistoryFilter query, CancellationToken cancellationToken = default) =>
        Read<DeviceHistory>(
            await ValueAsync(ScriptHostTargets.DevicesHistory, new ScriptHistoryRequest(SubjectId, deviceId, PoolContractJson.ToElement(query)), Json.ScriptHistoryRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.DevicesHistory);

    public async Task<SceneActivation> ActivateSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) =>
        Read<SceneActivation>(
            await ValueAsync(ScriptHostTargets.ScenesActivate, new ScriptIdRequest(SubjectId, sceneId), Json.ScriptIdRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.ScenesActivate);

    public async Task<IReadOnlyCollection<SceneSummary>> GetScenesAsync(CancellationToken cancellationToken = default) =>
        Read<IReadOnlyCollection<SceneSummary>>(
            await ValueAsync(ScriptHostTargets.ScenesList, new ScriptSubjectRequest(SubjectId), Json.ScriptSubjectRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.ScenesList);

    public async Task<SceneDetail> GetSceneAsync(Guid sceneId, CancellationToken cancellationToken = default) =>
        Read<SceneDetail>(
            await ValueAsync(ScriptHostTargets.ScenesGet, new ScriptIdRequest(SubjectId, sceneId), Json.ScriptIdRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.ScenesGet);

    public async Task<IReadOnlyCollection<WorkflowSummaryResponse>> ListWorkflowsAsync(CancellationToken cancellationToken = default) =>
        Read<IReadOnlyCollection<WorkflowSummaryResponse>>(
            await ValueAsync(ScriptHostTargets.WorkflowsList, new ScriptSubjectRequest(SubjectId), Json.ScriptSubjectRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.WorkflowsList);

    public async Task<WorkflowResponse> GetWorkflowAsync(Guid workflowId, CancellationToken cancellationToken = default) =>
        Read<WorkflowResponse>(
            await ValueAsync(ScriptHostTargets.WorkflowsGet, new ScriptIdRequest(SubjectId, workflowId), Json.ScriptIdRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.WorkflowsGet);

    public async Task<IReadOnlyDictionary<string, object?>> TriggerWorkflowAsync(
        Guid workflowId, IReadOnlyDictionary<string, object?>? inputs = null, CancellationToken cancellationToken = default)
    {
        var request = new ScriptTriggerRequest(SubjectId, workflowId, Carried(inputs));
        var answer = await scope.HostServices.UnboundedHostAsync(
            ScriptHostTargets.WorkflowsTrigger, request, Json.ScriptTriggerRequest, Json.ScriptTriggerResponse, PoolWork.ScriptTriggers, TokenOf(cancellationToken)).ConfigureAwait(false);
        return answer switch
        {
            { Outputs: { } outputs, Refused: null, Parked: null } => PoolJsonValues.ToClr(outputs)!,
            { Outputs: null, Refused: { } refused, Parked: null } => throw RefusalOf(refused),
            { Outputs: null, Refused: null, Parked: { } parked } => throw new WorkflowParkedException(parked.WorkflowId, parked.ExecutionId),
            _ => throw PoolAnswers.Malformed("The answer to a workflow trigger names exactly one of its outputs, a refusal or a parked run.", ScriptHostTargets.WorkflowsTrigger),
        };
    }

    public async Task<ScriptHelperValue?> GetHelperValueAsync(Guid helperId, CancellationToken cancellationToken = default) =>
        await ValueAsync(ScriptHostTargets.HelpersGet, new ScriptIdRequest(SubjectId, helperId), Json.ScriptIdRequest, cancellationToken).ConfigureAwait(false) is { } helper
            ? Read<ScriptHelperValue>(helper, ScriptHostTargets.HelpersGet)
            : null;

    public async Task<IReadOnlyList<ScriptHelperValue>> ListHelpersAsync(Guid? attachedToLogicalDeviceId = null, CancellationToken cancellationToken = default) =>
        Read<IReadOnlyList<ScriptHelperValue>>(
            await ValueAsync(ScriptHostTargets.HelpersList, new ScriptHelpersRequest(SubjectId, attachedToLogicalDeviceId), Json.ScriptHelpersRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.HelpersList);

    public Task SetHelperValueAsync(Guid helperId, string valueJson, CancellationToken cancellationToken = default) =>
        scope.HostServices.CallHostAsync(
            ScriptHostTargets.HelpersSet, new ScriptHelperSetRequest(SubjectId, helperId, valueJson), Json.ScriptHelperSetRequest, PoolProtocolJson.Default.PoolEmpty, TokenOf(cancellationToken));

    public Task IncrementHelperAsync(Guid helperId, long delta, CancellationToken cancellationToken = default) =>
        scope.HostServices.CallHostAsync(
            ScriptHostTargets.HelpersIncrement, new ScriptHelperIncrementRequest(SubjectId, helperId, delta), Json.ScriptHelperIncrementRequest, PoolProtocolJson.Default.PoolEmpty, TokenOf(cancellationToken));

    public Task SendNotificationAsync(string title, string message, string? level = null, Guid? userId = null, CancellationToken cancellationToken = default) =>
        scope.HostServices.CallHostAsync(
            ScriptHostTargets.Notify, new ScriptNotifyRequest(SubjectId, title, message, level, userId), Json.ScriptNotifyRequest, PoolProtocolJson.Default.PoolEmpty, TokenOf(cancellationToken));

    public async Task<IReadOnlyCollection<Room>> ListRoomsAsync(CancellationToken cancellationToken = default) =>
        Read<IReadOnlyCollection<Room>>(
            await ValueAsync(ScriptHostTargets.RoomsList, new ScriptSubjectRequest(SubjectId), Json.ScriptSubjectRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.RoomsList);

    public async Task<Home> GetHomeInfoAsync(CancellationToken cancellationToken = default) =>
        Read<Home>(
            await ValueAsync(ScriptHostTargets.HomeGet, new ScriptSubjectRequest(SubjectId), Json.ScriptSubjectRequest, cancellationToken).ConfigureAwait(false),
            ScriptHostTargets.HomeGet);

    private static IReadOnlyDictionary<string, JsonElement>? Carried(IReadOnlyDictionary<string, object?>? inputs)
    {
        try
        {
            return PluginValues.ToElements(inputs);
        }
        catch (PoolCallException exception)
        {
            throw HostCalls.ToPluginException(exception, ScriptHostTargets.WorkflowsTrigger);
        }
    }

    private static WorkflowStartRefusedException RefusalOf(ScriptStartRefusal refused)
    {
        try
        {
            return refused.Version is { } version
                ? new WorkflowVersionRefusedException(
                    refused.WorkflowId,
                    refused.Reason,
                    version.WorkflowId,
                    version.VersionId,
                    Read<IReadOnlyList<WorkflowCompilationDiagnostic>>(version.Problems, ScriptHostTargets.WorkflowsTrigger),
                    refused.Message,
                    null)
                : new WorkflowStartRefusedException(refused.WorkflowId, refused.Reason, refused.Message, null);
        }
        catch (ArgumentException exception)
        {
            throw PoolAnswers.Malformed(exception.Message, ScriptHostTargets.WorkflowsTrigger);
        }
    }

    private async Task<JsonElement?> ValueAsync<TRequest>(string target, TRequest request, JsonTypeInfo<TRequest> requestInfo, CancellationToken cancellationToken)
    {
        var answer = await scope.HostServices.CallHostAsync(target, request, requestInfo, Json.ScriptValueResponse, TokenOf(cancellationToken)).ConfigureAwait(false);
        return answer.Value;
    }

    private static T Read<T>(JsonElement? value, string target) =>
        value is { } element
            ? PoolAnswers.Read<T>(element, target)
            : throw PoolAnswers.Malformed("The host answered no value.", target);

    private CancellationToken TokenOf(CancellationToken given) => given.CanBeCanceled ? given : cancellationToken;
}

internal sealed class PoolHostClock(DateTimeOffset hostTime, TimeProvider local) : TimeProvider
{
    private readonly long start = local.GetTimestamp();

    public override DateTimeOffset GetUtcNow() => hostTime + local.GetElapsedTime(start);

    public override long GetTimestamp() => local.GetTimestamp();

    public override long TimestampFrequency => local.TimestampFrequency;

    public override TimeZoneInfo LocalTimeZone => local.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        local.CreateTimer(callback, state, dueTime, period);
}
