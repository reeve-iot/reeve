//! Reeve WASM plugin SDK example — Rust device-driver "MQTT switch".
//!
//! A sandboxed, polyglot device driver on the host-push lane (no WASI
//! 0.3 needed). The HOST owns the broker connection (coords from instance config,
//! credentials never enter the sandbox) and PUSHES each inbound message to
//! `on_event`; outbound, the host hands the guest canonical command intent through
//! `execute`. This example models a single on/off switch published under one topic.
//!
//! Wire contract (the `reeve:plugin@1.0.0` device-driver world):
//!
//!   describe (export): output = a PluginDescriptor (kind = deviceDriver)
//!   on_event (export): input  = { "type":"mqtt","topic","payload" } | { "type":"resync" }
//!                      output = "{}" (state is emitted via device_emit_* host imports)
//!   execute  (export): input  = { "deviceSourceId","deviceType","values":[…] }  (canonical)
//!                      output = "{}" (the command is translated + published via mqtt_publish)
//!
//! Build:
//!   cargo build --release --target wasm32-unknown-unknown
//! → target/wasm32-unknown-unknown/release/reeve_example_mqtt_device_driver.wasm

use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::{ConfigField, PluginDescriptor},
    export::{DeviceEvent, DriverCommand},
    host::{self, DiscoveredSwitchChannel},
};

/// The single device this example driver exposes. A real driver would derive the
/// source id (and the device set) from the inbound topic/payload.
const SOURCE_ID: &str = "mqtt-switch-1";
const STATE_TOPIC: &str = "home/switch1";
const COMMAND_TOPIC: &str = "home/switch1/set";
/// The canonical key of the switch's one channel, as announced with index 1.
const CHANNEL_KEY: &str = "switch.channels[1].isOn";

/// Report static metadata + the host-side config schema. `Topics` plus the broker
/// coords (`Host`/`Port`/`Username`/`Password`/`UseTls`) are consumed HOST-side and
/// stripped from the guest config KV; the `mqtt.outbound` permission gates the connection.
#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::device_driver("MQTT Switch Driver (Rust)")
        .with_description("Bridges a single on/off MQTT switch as a canonical device (Rust WASM SDK example).")
        .with_category("device-driver")
        .with_config_schema(vec![
            ConfigField::text("Topics", "Subscribe topics", true)
                .with_description("Comma-separated state topics, e.g. home/switch1"),
            ConfigField::text("Host", "Broker host", true),
        ])
        .with_requested_permissions(["mqtt.outbound"]);

    Ok(serde_json::to_string(&descriptor)?)
}

/// Handle one pushed inbound event. For an MQTT message we (re-)announce the device
/// via the canonical raw discovery escape hatch and emit its current state; a resync
/// just re-announces. State for an UNregistered source no-ops host-side, so we always
/// announce before emitting.
#[plugin_fn]
pub fn on_event(input: String) -> FnResult<String> {
    let event: DeviceEvent = serde_json::from_str(&input)?;

    if event.is_resync() {
        announce()?;
        return Ok("{}".to_string());
    }

    if event.is_mqtt() {
        let payload = event.payload.unwrap_or_default();
        let is_on = matches!(payload.trim().to_ascii_uppercase().as_str(), "ON" | "1" | "TRUE");

        announce()?;
        let state = serde_json::json!({ "type": "Switch", "channels": [{ "index": 1, "isOn": is_on }] }).to_string();
        host::device_emit_state(SOURCE_ID, &state)?;
        host::device_emit_availability(SOURCE_ID, true)?;
    }

    Ok("{}".to_string())
}

/// Execute one canonical outbound command: translate the canonical channel
/// toggle to the vendor wire form ("ON"/"OFF") and publish it. All vendor translation
/// happens HERE in the guest — the host performs no coercion.
#[plugin_fn]
pub fn execute(input: String) -> FnResult<String> {
    let command: DriverCommand = serde_json::from_str(&input)?;

    for value in &command.values {
        if value.key == CHANNEL_KEY && value.kind == "Toggle" {
            let wire = if value.bool_value.unwrap_or(false) { "ON" } else { "OFF" };
            host::mqtt_publish(COMMAND_TOPIC, wire, 1, false)?;
        }
    }

    Ok("{}".to_string())
}

/// Announce the device as a fully-TYPED canonical switch (one controllable channel) — the host registers a
/// `DiscoveredSwitchDevice` with canonical capabilities, not just a raw unknown device. Idempotent — the
/// host upserts by source id. (For a device with no canonical class, `host::device_emit_unknown` emits the
/// raw escape hatch instead.)
fn announce() -> FnResult<()> {
    let features = serde_json::json!({
        "channels": [ DiscoveredSwitchChannel {
            index: 1,
            name: "Switch".to_string(),
            state_key: "state".to_string(),
            is_controllable: true,
        } ],
    });
    host::device_emit_discovered("switch", SOURCE_ID, Some("MQTT Switch 1"), Some(STATE_TOPIC), features)?;
    Ok(())
}
