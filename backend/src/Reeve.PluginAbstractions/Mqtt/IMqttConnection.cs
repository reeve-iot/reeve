namespace Reeve.PluginAbstractions.Mqtt;

/// <summary>The framework owns all MQTT boilerplate (reconnect/backoff, Last-Will, replica-unique
/// client-id, auto-resubscribe); the plugin only declares intent. Lifetime is plugin-owned: create in StartAsync, ConnectAsync once, dispose in StopAsync.</summary>
public interface IMqttConnection : IAsyncDisposable
{
    /// <summary>True when the underlying client currently holds a live broker connection.</summary>
    bool IsConnected { get; }

    /// <summary>Starts the connection and its reconnect loop. Returns once STARTED — does NOT block
    /// until the first successful connect.</summary>
    Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>QoS/retain come from <paramref name="message"/>. <see cref="MqttOutboundMessage.ExpirySeconds"/>
    /// applies only when the connection negotiated MQTT5 — silently ignored otherwise.</summary>
    Task PublishAsync(MqttOutboundMessage message, CancellationToken cancellationToken);

    /// <summary>Keyed by (TopicFilter, ConsumeMode): re-subscribing the SAME mode replaces the
    /// handler; a DIFFERENT mode adds an independent, coexisting subscription. The handler always sees the real topic, never a $share/ prefix.</summary>
    Task SubscribeAsync(MqttSubscription subscription, CancellationToken cancellationToken);

    /// <summary>Identified by the ORIGINAL <paramref name="topicFilter"/> passed to SubscribeAsync,
    /// never the <c>$share/...</c> wire form. Stops re-applying it on reconnect.</summary>
    Task UnsubscribeAsync(string topicFilter, CancellationToken cancellationToken);
}
