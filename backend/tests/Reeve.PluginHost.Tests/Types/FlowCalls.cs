using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Tests.Types;

internal static class FlowCalls
{
    public static readonly Guid UserId = Guid.Parse("5d0c7a1e-3b24-4f8e-9a61-2c7e8b4d1f03");

    public static Task<FlowStepAnswer> ConfigStartAsync(PoolRig rig, Guid binding) =>
        CallInScopeAsync(rig, binding, FlowTargets.ConfigStart, new PoolEmpty(), PoolProtocolJson.Default.PoolEmpty, PoolPluginJson.Default.FlowStepAnswer);

    public static Task<FlowResultWire> ConfigSubmitAsync(PoolRig rig, Guid binding, string stepId, IReadOnlyDictionary<string, JsonElement>? answers = null, ConfigFlowContextWire? context = null) =>
        CallInScopeAsync(rig, 
            binding,
            FlowTargets.ConfigSubmit,
            new ConfigSubmitRequest(stepId, answers ?? Answers(), context ?? ConfigContext()),
            PoolPluginJson.Default.ConfigSubmitRequest,
            PoolPluginJson.Default.FlowResultWire);

    public static Task<PoolEmpty> ConfigEndedAsync(PoolRig rig, Guid binding, string flowId, FlowEndReason reason) =>
        CallInScopeAsync(rig, binding, FlowTargets.ConfigEnded, new FlowEndedRequest(flowId, reason), PoolPluginJson.Default.FlowEndedRequest, PoolProtocolJson.Default.PoolEmpty);

    public static Task<FlowStepAnswer> RepairStartAsync(PoolRig rig, Guid binding, string repairFlowId, Guid? instanceId = null) =>
        CallInScopeAsync(rig, binding, FlowTargets.RepairStart, new RepairStartRequest(repairFlowId, instanceId ?? Guid.NewGuid()), PoolPluginJson.Default.RepairStartRequest, PoolPluginJson.Default.FlowStepAnswer);

    public static Task<FlowResultWire> RepairSubmitAsync(PoolRig rig, Guid binding, string repairFlowId, string stepId, IReadOnlyDictionary<string, JsonElement>? answers = null, RepairFlowContextWire? context = null) =>
        CallInScopeAsync(rig, 
            binding,
            FlowTargets.RepairSubmit,
            new RepairSubmitRequest(repairFlowId, stepId, answers ?? Answers(), context ?? RepairContext(Guid.NewGuid())),
            PoolPluginJson.Default.RepairSubmitRequest,
            PoolPluginJson.Default.FlowResultWire);

    public static Task<FlowResultWire> ActionSubmitAsync(PoolRig rig, Guid binding, Guid instanceId, string actionId, string stepId, IReadOnlyDictionary<string, JsonElement>? answers = null, ActionContextWire? context = null) =>
        CallInScopeAsync(rig, 
            binding,
            FlowTargets.ActionSubmit,
            new ActionSubmitRequest(instanceId, actionId, stepId, answers ?? Answers(), context ?? ActionContext()),
            PoolPluginJson.Default.ActionSubmitRequest,
            PoolPluginJson.Default.FlowResultWire);

    public static Task<FlowStepAnswer> ActionStartAsync(PoolRig rig, Guid instanceId, string actionId) =>
        rig.CallAsync(FlowTargets.ActionStart, new ActionStartRequest(instanceId, actionId), PoolPluginJson.Default.ActionStartRequest, PoolPluginJson.Default.FlowStepAnswer, null, CancellationToken.None);

    public static Task<PoolEmpty> ActionEndedAsync(PoolRig rig, Guid instanceId, string actionId, string flowId, FlowEndReason reason) =>
        rig.CallAsync(
            FlowTargets.ActionEnded,
            new ActionEndedRequest(instanceId, actionId, flowId, reason),
            PoolPluginJson.Default.ActionEndedRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            CancellationToken.None);

    private static Task<TResponse> CallInScopeAsync<TRequest, TResponse>(
        PoolRig rig,
        Guid bindingId,
        string target,
        TRequest request,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo) =>
        rig.Pair.A.CallAsync(
            target,
            request,
            requestInfo,
            responseInfo,
            null,
            new Dictionary<string, string> { [PoolRequestMeta.Binding] = bindingId.ToString("N") },
            CancellationToken.None);

    public static Dictionary<string, JsonElement> Answers(params (string Key, object? Value)[] values) =>
        values.ToDictionary(pair => pair.Key, pair => JsonSerializer.SerializeToElement(pair.Value));

    public static Dictionary<string, IReadOnlyDictionary<string, JsonElement>> Prior(params (string Step, Dictionary<string, JsonElement> Answers)[] steps) =>
        steps.ToDictionary(step => step.Step, step => (IReadOnlyDictionary<string, JsonElement>)step.Answers);

    public static ConfigFlowContextWire ConfigContext(string flowId = "flow-1", Dictionary<string, IReadOnlyDictionary<string, JsonElement>>? prior = null, OAuthWire? oauth = null, Guid? pending = null) =>
        new(flowId, UserId, prior ?? new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(), oauth, pending);

    public static RepairFlowContextWire RepairContext(Guid instanceId, Guid? issueId = null, string flowId = "repair-1") =>
        new(flowId, UserId, instanceId, issueId ?? Guid.NewGuid(), new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>());

    public static ActionContextWire ActionContext(string flowId = "action-1", Dictionary<string, IReadOnlyDictionary<string, JsonElement>>? prior = null) =>
        new(flowId, UserId, prior ?? new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>());
}
