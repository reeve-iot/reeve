namespace Reeve.PluginAbstractions.Mqtt;

/// <summary>Delivery reliability mapped 1:1 to the MQTT Quality-of-Service level. Values match the wire QoS
/// numbers (0/1/2) deliberately, so the mapping is a cast.</summary>
public enum MqttReliability
{
    /// <summary>QoS 0 — fire-and-forget. No broker acknowledgement; a message may be lost on disconnect.</summary>
    AtMostOnce = 0,

    /// <summary>QoS 1 — acknowledged delivery; the message arrives at least once (duplicates possible).</summary>
    AtLeastOnce = 1,

    /// <summary>QoS 2 — exactly-once via a four-packet handshake. Offered for completeness; unused.</summary>
    ExactlyOnce = 2,
}
