using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Serialization;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class ScriptHostEndpoints(HostEndpoints endpoints, IScriptHostServicesFactory scripts, ILogger<ScriptHostEndpoints> logger) : IPoolHostEndpoints
{
    public void Register(PoolSession session, PoolReplicaId replicaId)
    {
        var json = PoolScriptJson.Default;
        var empty = PoolProtocolJson.Default.PoolEmpty;

        Handle(session, replicaId, ScriptHostTargets.DevicesControl, json.ScriptDeviceCommandRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.ControlDeviceAsync(request.DeviceId, PoolContractJson.FromElement<CanonicalDeviceCommandRequest>(request.Command), ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.DevicesRawProperties, json.ScriptRawPropertiesRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.SetRawPropertiesAsync(request.DeviceId, request.Properties, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.DevicesGet, json.ScriptIdRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.GetDeviceAsync(request.Id, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.DevicesList, json.ScriptSubjectRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, _, ct) => Value(await call.Host.ListDevicesAsync(ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.DevicesMany, json.ScriptDevicesRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.GetDevicesAsync(request.DeviceIds, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.DevicesHistory, json.ScriptHistoryRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.GetDeviceHistoryAsync(request.DeviceId, PoolContractJson.FromElement<DeviceHistoryFilter>(request.Filter), ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.ScenesActivate, json.ScriptIdRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.ActivateSceneAsync(request.Id, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.ScenesList, json.ScriptSubjectRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, _, ct) => Value(await call.Host.GetScenesAsync(ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.ScenesGet, json.ScriptIdRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.GetSceneAsync(request.Id, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.WorkflowsList, json.ScriptSubjectRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, _, ct) => Value(await call.Host.ListWorkflowsAsync(ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.WorkflowsGet, json.ScriptIdRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.GetWorkflowAsync(request.Id, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.WorkflowsTrigger, json.ScriptTriggerRequest, json.ScriptTriggerResponse, request => request.SubjectId, TriggerAsync);
        Handle(session, replicaId, ScriptHostTargets.HelpersGet, json.ScriptIdRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => await call.Host.GetHelperValueAsync(request.Id, ct).ConfigureAwait(false) is { } helper
                ? Value(helper)
                : new ScriptValueResponse(null));
        Handle(session, replicaId, ScriptHostTargets.HelpersList, json.ScriptHelpersRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, request, ct) => Value(await call.Host.ListHelpersAsync(request.AttachedToLogicalDeviceId, ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.HelpersSet, json.ScriptHelperSetRequest, empty, request => request.SubjectId,
            async (call, request, ct) =>
            {
                await call.Host.SetHelperValueAsync(request.HelperId, request.ValueJson, ct).ConfigureAwait(false);
                return new PoolEmpty();
            });
        Handle(session, replicaId, ScriptHostTargets.HelpersIncrement, json.ScriptHelperIncrementRequest, empty, request => request.SubjectId,
            async (call, request, ct) =>
            {
                await call.Host.IncrementHelperAsync(request.HelperId, request.Delta, ct).ConfigureAwait(false);
                return new PoolEmpty();
            });
        Handle(session, replicaId, ScriptHostTargets.Notify, json.ScriptNotifyRequest, empty, request => request.SubjectId,
            async (call, request, ct) =>
            {
                await call.Host.SendNotificationAsync(request.Title, request.Message, request.Level, request.UserId, ct).ConfigureAwait(false);
                return new PoolEmpty();
            });
        Handle(session, replicaId, ScriptHostTargets.RoomsList, json.ScriptSubjectRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, _, ct) => Value(await call.Host.ListRoomsAsync(ct).ConfigureAwait(false)));
        Handle(session, replicaId, ScriptHostTargets.HomeGet, json.ScriptSubjectRequest, json.ScriptValueResponse, request => request.SubjectId,
            async (call, _, ct) => Value(await call.Host.GetHomeInfoAsync(ct).ConfigureAwait(false)));
    }

    private void Handle<TRequest, TResponse>(
        PoolSession session,
        PoolReplicaId replicaId,
        string target,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<TRequest, Guid> subjectOf,
        Func<ScriptCall, TRequest, CancellationToken, Task<TResponse>> handler) =>
        endpoints.Handle(
            session,
            replicaId,
            target,
            requestInfo,
            responseInfo,
            subjectOf,
            (binding, request, cancellationToken) => handler(CallOf(binding, cancellationToken), request, cancellationToken),
            BindingKinds.Type);

    private ScriptCall CallOf(PooledBinding binding, CancellationToken cancellationToken)
    {
        if (!binding.HostServices.GrantedPermissions.Contains(PluginPermissions.WorkflowsScriptHost, StringComparer.Ordinal))
        {
            throw new PluginPermissionDeniedException(PluginPermissions.WorkflowsScriptHost);
        }

        var run = binding.Run ?? throw new PoolCallException(
            ScriptHostCodes.NoRunContext,
            "The script host serves a block only while it executes in a workflow run on the backend that hosts its pool. This scope carries no run: it belongs to a forwarded execution, a trigger, an alert subscriber or a flow, and a script host call is not served there.");
        return new ScriptCall(run, binding.Ended, scripts.Create(run.OwnerUserId, run.ExecutionId, logger, cancellationToken));
    }

    private static async Task<ScriptTriggerResponse> TriggerAsync(ScriptCall call, ScriptTriggerRequest request, CancellationToken cancellationToken)
    {
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, call.Ended);
        try
        {
            var outputs = await ScriptHostServices.WithTriggerChainAsync(
                call.Run.TriggerChain,
                () => call.Host.TriggerWorkflowAsync(request.WorkflowId, PoolJsonValues.ToClr(request.Inputs), bound.Token)).ConfigureAwait(false);
            return new ScriptTriggerResponse(WriteOutputs(request.WorkflowId, outputs), null, null);
        }
        catch (WorkflowVersionRefusedException refused)
        {
            return new ScriptTriggerResponse(
                null,
                new ScriptStartRefusal(
                    refused.WorkflowId,
                    refused.Reason,
                    PoolCallLimits.CutMessage(refused.Message),
                    new ScriptRefusedVersion(refused.RefusedWorkflowId, refused.RefusedVersionId, PoolContractJson.ToElement(refused.Problems))),
                null);
        }
        catch (WorkflowStartRefusedException refused)
        {
            return new ScriptTriggerResponse(null, new ScriptStartRefusal(refused.WorkflowId, refused.Reason, PoolCallLimits.CutMessage(refused.Message), null), null);
        }
        catch (WorkflowParkedException parked)
        {
            return new ScriptTriggerResponse(null, null, new ScriptParkedRun(parked.WorkflowId, parked.ExecutionId));
        }
    }

    private static Dictionary<string, JsonElement> WriteOutputs(Guid workflowId, IReadOnlyDictionary<string, object?> outputs)
    {
        var written = new Dictionary<string, JsonElement>(outputs.Count, StringComparer.Ordinal);
        foreach (var (name, value) in outputs)
        {
            try
            {
                written[name] = value is null
                    ? JsonSerializer.SerializeToElement<object?>(null)
                    : JsonSerializer.SerializeToElement(value, value.GetType(), JsonSerializerOptionsDefaults.CanonicalWire);
            }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or JsonException)
            {
                throw new PoolCallException(
                    PluginCallCodes.ValueNotCarried,
                    $"The output '{PoolCallLimits.CutTo(name, 128)}' of the workflow '{workflowId}' holds a {value!.GetType().Name}, which cannot be carried to the pool as JSON.");
            }
        }

        return written;
    }

    private static ScriptValueResponse Value<T>(T value) => new(PoolContractJson.ToElement(value));

    private sealed record ScriptCall(PooledRunContext Run, CancellationToken Ended, IScriptHostServices Host);
}
