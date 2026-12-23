using System.Text.Json;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Tests.NativePlugins;

internal static class NativeSteps
{
    private static readonly PoolPluginJson Json = PoolPluginJson.Default;

    public static JsonElement Submit(string target, Guid instanceId, Guid binding)
    {
        var scope = new StepScope(binding, "replica-1", null, new ScopeGrant(NativeRig.TypeId, string.Empty, string.Empty, "replica-1", [], true, [], 2, [], null, 100, null));
        return target == FlowTargets.InstanceActionSubmit
            ? JsonSerializer.SerializeToElement(new InstanceActionSubmitRequest(instanceId, new ActionSubmitRequest(instanceId, "reset", "first", Answers, new ActionContextWire("flow", Guid.Empty, Prior)), scope), Json.InstanceActionSubmitRequest)
            : JsonSerializer.SerializeToElement(new InstanceRepairSubmitRequest(instanceId, NativeRig.TypeId, new RepairSubmitRequest("reset", "first", Answers, new RepairFlowContextWire("flow", Guid.Empty, instanceId, Guid.Empty, Prior)), scope), Json.InstanceRepairSubmitRequest);
    }

    private static Dictionary<string, JsonElement> Answers => [];

    private static Dictionary<string, IReadOnlyDictionary<string, JsonElement>> Prior => [];
}
