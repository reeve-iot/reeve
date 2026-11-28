namespace Reeve.PluginAbstractions.Mqtt;

/// <summary>How a subscription is consumed across replicas: raw topic filter on every replica (each gets a copy), or
/// rewritten to a shared <c>$share/reeve-{Role}/...</c> group so the broker delivers each message to exactly one replica. High-volume state streams shard; control-plane topics needing a warm registry or retained snapshots broadcast.</summary>
public enum MqttConsumeMode
{
    /// <summary>Every replica subscribes the raw filter and receives its own copy of each message.</summary>
    Broadcast,

    /// <summary>The filter is rewritten to a <c>$share/reeve-{Role}/...</c> shared subscription so the broker delivers
    /// each message to exactly one replica in the group (Mosquitto: round-robin).</summary>
    SharedAcrossReplicas,
}
