namespace Reeve.PluginAbstractions.Mqtt;

/// <summary>A message to publish. <paramref name="ExpirySeconds"/> (MQTT5 Message Expiry) is silently ignored
/// under MQTT 3.1.1 — use a short value on commands so a queued one cannot fire minutes late.</summary>
public sealed record MqttOutboundMessage(
    string Topic,
    string Payload,
    MqttReliability Reliability = MqttReliability.AtMostOnce,
    bool Retain = false,
    int? ExpirySeconds = null);

/// <summary>A single inbound message. <paramref name="Topic"/> is always the REAL topic the broker delivered
/// on — for a shared subscription, the broker has already stripped the $share/&lt;group&gt;/ prefix.</summary>
public sealed record MqttInboundMessage(string Topic, string Payload)
{
    /// <summary>True when the broker replayed a stored message rather than a device reporting now — a replay carries
    /// no fresh reading.</summary>
    public bool Retain { get; init; }
}

/// <summary>A subscription request. <paramref name="Handler"/> exceptions are caught and logged by the
/// framework, so one bad message never tears down the receive loop; <paramref name="TopicFilter"/> is the plugin's original filter — the framework derives any $share/ wire form internally.</summary>
public sealed record MqttSubscription(
    string TopicFilter,
    MqttReliability Reliability,
    MqttConsumeMode ConsumeMode,
    Func<MqttInboundMessage, CancellationToken, Task> Handler);

/// <summary>The MQTT Last-Will the broker publishes if the connection drops ungracefully — the basis for
/// Will-driven health. House policy is QoS 1, retained.</summary>
public sealed record MqttWill(
    string Topic,
    string Payload,
    MqttReliability Reliability = MqttReliability.AtLeastOnce,
    bool Retain = true);

/// <summary>Symmetric counterpart to <see cref="MqttWill"/>: published after EVERY successful (re)connect,
/// specifically after auto-resubscribe completes, so a consumer that re-announces on connect needs no hook of its own. House policy mirrors the Will: QoS 1, retained.</summary>
public sealed record MqttBirth(
    string Topic,
    string Payload,
    MqttReliability Reliability = MqttReliability.AtLeastOnce,
    bool Retain = true);

/// <summary>Per-call options to obtain an <see cref="IMqttConnection"/>. Name the broker in <paramref name="Host"/>:
/// a request without one is refused, because Reeve runs no broker of its own. An unset <paramref name="Port"/> is 1883, or 8883 when <paramref name="UseTls"/> is on;
/// the credentials are exactly the ones supplied here. <paramref name="Role"/> becomes the shared-subscription group <c>sh-{Role}</c>; <paramref name="CaFilePath"/> pins a custom trust anchor when set (always validated, no accept-any mode).</summary>
public sealed record MqttConnectionOptions(
    string Role,
    MqttWill? Will = null,
    MqttBirth? Birth = null,
    bool UseTls = false,
    bool UseMqtt5 = false,
    string? Host = null,
    int? Port = null,
    string? Username = null,
    string? Password = null,
    string? CaFilePath = null);
