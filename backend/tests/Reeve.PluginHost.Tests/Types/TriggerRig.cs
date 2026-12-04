using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.PluginHost.Tests.Types;

internal static class TriggerRig
{
    public const string Firing = "pool-fixture.firing-trigger";
    public const string Gated = "pool-fixture.gated-start-trigger";

    public static TriggerArmRequest Arm(string triggerTypeId, params (string Key, string Value)[] config) =>
        new(triggerTypeId, Guid.NewGuid(), config.ToDictionary(pair => pair.Key, pair => pair.Value));

    public static string GateIn(ProbeFile probe, string name) => Path.Combine(Path.GetDirectoryName(probe.Path)!, name);

    public static void Release(string gatePath) => File.WriteAllText(gatePath, "released");

    public static async Task<Guid> OpenTriggerScopeAsync(this PoolRig rig, string assemblySha256 = "sha-1", Guid? subjectId = null)
    {
        var bindingId = Guid.NewGuid();
        await rig.OpenScopeAsync(bindingId, assemblySha256, subjectId: subjectId);
        return bindingId;
    }

    public static Task<PoolEmpty> ArmAsync(this PoolRig rig, Guid bindingId, TriggerArmRequest request, CancellationToken cancellationToken = default) =>
        rig.Pair.A.CallAsync(
            TriggerTargets.Arm,
            request,
            PoolPluginJson.Default.TriggerArmRequest,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta(bindingId),
            cancellationToken);

    public static Task<PoolEmpty> StopTriggerAsync(this PoolRig rig, Guid bindingId, CancellationToken cancellationToken = default) =>
        rig.Pair.A.CallAsync(
            TriggerTargets.Stop,
            new PoolEmpty(),
            PoolProtocolJson.Default.PoolEmpty,
            PoolProtocolJson.Default.PoolEmpty,
            null,
            BindingMeta(bindingId),
            cancellationToken);

    public static async Task<PoolCallException> ArmFailureAsync(this PoolRig rig, Guid bindingId, TriggerArmRequest request) =>
        await Assert.ThrowsAsync<PoolCallException>(() => rig.ArmAsync(bindingId, request));

    private static Dictionary<string, string> BindingMeta(Guid bindingId) =>
        new() { [PoolRequestMeta.Binding] = bindingId.ToString("N") };
}
