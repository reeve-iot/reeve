namespace Reeve.PluginAbstractions;

/// <summary>Which plugin kind a WASM module implements, from its <c>describe()</c> export. Reported
/// by NAME (case-insensitive), not ordinal — reordering is harmless, but new kinds should still be appended for clarity.</summary>
public enum WasmPluginKind
{
    /// <summary>Pure inputs→outputs workflow block. No capability host-imports.</summary>
    Block = 0,

    /// <summary>Notification sink: an <c>INotificationSink</c> delivered via capability host-imports.</summary>
    NotificationSink = 1,

    /// <summary>A non-empty but unrecognised kind (future kind, or a typo) — the loader REFUSES such
    /// a module rather than silently treating it as <see cref="Block"/>. An absent/empty kind still defaults to Block.</summary>
    Unknown = 2,

    /// <summary>HTTP endpoint: an <c>IHttpEndpointPlugin</c> handling inbound HTTP at a host-prefixed
    /// route, gated by the <c>http.endpoints</c> permission.</summary>
    HttpEndpoint = 3,

    /// <summary>Trigger: an <c>ITriggerPlugin</c> the host PUSHES events to via <c>on_event</c> (the
    /// host owns the subscription). The guest returns a fire-decision.</summary>
    Trigger = 4,

    /// <summary>MQTT subscribe: an ingest-only <c>IInputPlugin</c>. The host owns the managed MQTT
    /// connection and PUSHES messages to <c>on_event</c>; the guest emits state via <c>device_emit_*</c>.</summary>
    MqttSubscriber = 5,

    /// <summary>Full <c>IInputPlugin</c> driver. Inbound mirrors <see cref="MqttSubscriber"/>; outbound,
    /// the host hands canonical command intent through <c>execute</c> and the guest translates to vendor wire form.</summary>
    DeviceDriver = 6,
}
