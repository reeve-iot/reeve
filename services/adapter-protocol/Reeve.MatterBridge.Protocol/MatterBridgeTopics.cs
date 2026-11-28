using Reeve.Adapters.Protocol;

namespace Reeve.MatterBridge.Protocol;

/// <summary>MQTT topic helpers for the Matter bridge; all topics live under
/// <c>reeve/adapters/matter-bridge/{instance}/…</c>.</summary>
public static class MatterBridgeTopics
{
    /// <summary>The fixed adapter-type segment for the Matter bridge.</summary>
    public const string AdapterType = "matter-bridge";

    /// <summary>The default bridge instance id when an operator runs a single bridge.</summary>
    public const string DefaultInstance = "matter-bridge-1";

    private static string Base(string instance) => $"{AdapterTopics.Root}/{AdapterType}/{instance}";

    /// <summary>Bridge health / availability — retained, QoS1, LWT = Offline.</summary>
    public static string Health(string instance = DefaultInstance)
        => $"{Base(instance)}/health";

    /// <summary>Full exposed-set snapshot — retained, QoS1 (birth / resync).</summary>
    public static string ExposeSnapshot(string instance = DefaultInstance)
        => $"{Base(instance)}/expose/snapshot";

    /// <summary>One device added to the exposed set — QoS1.</summary>
    /// <remarks>Payload: <see cref="MatterBridgeExposeDevice"/>.</remarks>
    public static string ExposeAdd(string instance = DefaultInstance)
        => $"{Base(instance)}/expose/add";

    /// <summary>One device removed from the exposed set (by LogicalDeviceId) — QoS1.</summary>
    public static string ExposeRemove(string instance = DefaultInstance)
        => $"{Base(instance)}/expose/remove";

    /// <summary>Live canonical-state stream — QoS0, non-retained.</summary>
    public static string EventsState(string instance = DefaultInstance)
        => $"{Base(instance)}/events/state";

    /// <summary>Matter-originated canonical commands — QoS1 over a persistent session.</summary>
    public static string CommandsCanonical(string instance = DefaultInstance)
        => $"{Base(instance)}/commands/canonical";

    /// <summary>Per-correlation response to a canonical command — QoS1.</summary>
    public static string CommandsCanonicalResponse(string correlationId, string instance = DefaultInstance)
        => $"{Base(instance)}/commands/canonical/responses/{correlationId}";

    /// <summary>Wildcard subscription for all canonical command responses.</summary>
    public static string CommandsCanonicalResponsesWildcard(string instance = DefaultInstance)
        => $"{Base(instance)}/commands/canonical/responses/+";

    /// <summary>Matter-originated scene activations — QoS1.</summary>
    public static string CommandsScene(string instance = DefaultInstance)
        => $"{Base(instance)}/commands/scene";

    /// <summary>Per-correlation response to a scene activation — QoS1.</summary>
    public static string CommandsSceneResponse(string correlationId, string instance = DefaultInstance)
        => $"{Base(instance)}/commands/scene/responses/{correlationId}";

    /// <summary>Wildcard subscription for all scene activation responses.</summary>
    public static string CommandsSceneResponsesWildcard(string instance = DefaultInstance)
        => $"{Base(instance)}/commands/scene/responses/+";

    /// <summary>Commissioning state (QR / pairing codes) — NON-retained, on-demand.</summary>
    public static string CommissioningState(string instance = DefaultInstance)
        => $"{Base(instance)}/commissioning/state";

    /// <summary>Operator commissioning control (open-window / remove-fabric / rotate) — QoS1.</summary>
    public static string CommissioningRequest(string instance = DefaultInstance)
        => $"{Base(instance)}/commissioning/request";

    /// <summary>Current fabric list — retained, QoS1.</summary>
    public static string FabricList(string instance = DefaultInstance)
        => $"{Base(instance)}/fabric/list";

    /// <summary>Fabric added/removed deltas — QoS1.</summary>
    public static string FabricEvents(string instance = DefaultInstance)
        => $"{Base(instance)}/fabric/events";
}
