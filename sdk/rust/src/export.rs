//! Guest-export scaffolding.
//!
//! Extism exports take no typed args: they read the plugin INPUT buffer and
//! write the OUTPUT buffer; on failure they signal an Extism error and return a
//! non-zero code. With `extism-pdk` the `#[plugin_fn]` macro hides most of that,
//! giving exports an `(input) -> FnResult<output>` shape.
//!
//! This module provides:
//! * typed input/output shapes for the workflow-block and notification-sink
//!   worlds ([`BlockExecuteInput`], [`BlockExecuteOutput`], [`NotificationInput`],
//!   [`ChannelTestResult`]);
//! * small helpers to read JSON input and produce JSON output;
//! * convenience for turning a [`crate::error::HostError`] into an Extism error.
//!
//! See [`crate`]-level docs for the full `#[plugin_fn]` export examples.

use std::collections::BTreeMap;

use extism_pdk::{Error as PdkError, FnResult, WithReturnCode};
use serde::{Deserialize, Serialize};

use crate::error::HostError;

/// Input to a workflow-block `execute`: `{ "blockTypeId", "inputs": {port:value} }`.
/// Port values are arbitrary JSON.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BlockExecuteInput {
    /// Which block to run.
    pub block_type_id: String,
    /// Input-port values, keyed by port `name`.
    #[serde(default)]
    pub inputs: BTreeMap<String, serde_json::Value>,
}

impl BlockExecuteInput {
    /// Borrow an input port's value, if present.
    pub fn get(&self, port: &str) -> Option<&serde_json::Value> {
        self.inputs.get(port)
    }

    /// Get a required string-typed input port, or an error suitable for
    /// returning from `execute`.
    pub fn require_str(&self, port: &str) -> Result<&str, PdkError> {
        match self.inputs.get(port).and_then(|v| v.as_str()) {
            Some(s) => Ok(s),
            None => Err(PdkError::msg(format!("missing required input: {port}"))),
        }
    }
}

/// Output of a workflow-block `execute`: `{ "outputs": {port:value} }`.
#[derive(Debug, Clone, Default, Serialize)]
pub struct BlockExecuteOutput {
    /// Output-port values, keyed by port `name`.
    pub outputs: BTreeMap<String, serde_json::Value>,
}

impl BlockExecuteOutput {
    /// An empty output set.
    pub fn new() -> Self {
        Self::default()
    }

    /// Set an output port (chaining).
    pub fn with(mut self, port: impl Into<String>, value: impl Into<serde_json::Value>) -> Self {
        self.outputs.insert(port.into(), value.into());
        self
    }

    /// Set an output port (mutating).
    pub fn set(&mut self, port: impl Into<String>, value: impl Into<serde_json::Value>) {
        self.outputs.insert(port.into(), value.into());
    }

    /// Serialize to the output JSON string.
    pub fn to_json(&self) -> Result<String, PdkError> {
        serde_json::to_string(self).map_err(PdkError::from)
    }
}

/// Input to `send`: `{ "title", "message", "level"?, "userId"? }`.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NotificationInput {
    /// Notification title.
    pub title: String,
    /// Notification body.
    pub message: String,
    /// Optional level (host-defined name).
    #[serde(default)]
    pub level: Option<String>,
    /// Optional target user id.
    #[serde(default)]
    pub user_id: Option<String>,
}

/// One element of `test`'s output array:
/// `{ "channelName", "success", "errorMessage"? }`.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ChannelTestResult {
    /// The channel this result is for.
    pub channel_name: String,
    /// Whether a test delivery to it succeeded.
    pub success: bool,
    /// Failure reason, when `success` is false.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error_message: Option<String>,
}

impl ChannelTestResult {
    /// A successful channel test.
    pub fn ok(channel_name: impl Into<String>) -> Self {
        ChannelTestResult {
            channel_name: channel_name.into(),
            success: true,
            error_message: None,
        }
    }

    /// A failed channel test with a reason.
    pub fn failed(channel_name: impl Into<String>, error_message: impl Into<String>) -> Self {
        ChannelTestResult {
            channel_name: channel_name.into(),
            success: false,
            error_message: Some(error_message.into()),
        }
    }
}

/// Input to a `handle_peer_call` export. Parse it with [`crate::parse_input`]. `payload` and the reply
/// string are an OPAQUE contract between the two plugins — the host neither defines nor inspects them.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PeerCallInput {
    /// Plugin type id of the calling plugin.
    pub caller_plugin_type_id: String,
    /// Instance id (GUID string) of the calling plugin.
    pub caller_instance_id: String,
    /// The request payload, as defined by the two plugins' contract.
    pub payload: String,
}

/// Input to `handle_request`. `path` is the segment BELOW the host prefix
/// (`api/plugins/{pluginTypeId}/...`); `query` is the raw query string (no `?`).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EndpointRequest {
    /// HTTP method (e.g. "GET").
    pub method: String,
    /// Path below the host prefix.
    pub path: String,
    /// Raw query string (no leading `?`), when present.
    #[serde(default)]
    pub query: Option<String>,
    /// Request headers, keyed by name.
    #[serde(default)]
    pub headers: BTreeMap<String, String>,
    /// Request body, when present.
    #[serde(default)]
    pub body: Option<String>,
}

/// Output of `handle_request`: `{ "status", "headers": {name:value}, "body"? }`.
#[derive(Debug, Clone, Serialize)]
pub struct EndpointResponse {
    /// HTTP status code the host writes.
    pub status: u16,
    /// Response headers, keyed by name.
    pub headers: BTreeMap<String, String>,
    /// Response body, when present.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub body: Option<String>,
}

impl EndpointResponse {
    /// A response with the given status and no headers/body.
    pub fn new(status: u16) -> Self {
        EndpointResponse {
            status,
            headers: BTreeMap::new(),
            body: None,
        }
    }

    /// A `200 OK` response carrying `body`.
    pub fn ok(body: impl Into<String>) -> Self {
        EndpointResponse {
            status: 200,
            headers: BTreeMap::new(),
            body: Some(body.into()),
        }
    }

    /// Set the body (chaining).
    pub fn with_body(mut self, body: impl Into<String>) -> Self {
        self.body = Some(body.into());
        self
    }

    /// Add a response header (chaining).
    pub fn with_header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.headers.insert(name.into(), value.into());
        self
    }

    /// Serialize to the `handle_request` output JSON string.
    pub fn to_json(&self) -> Result<String, PdkError> {
        serde_json::to_string(self).map_err(PdkError::from)
    }
}

/// Input to `on_event` for the host-push worlds. The host serialises one pushed
/// event under a `type` discriminator:
/// * `type = "mqtt"` (mqtt-subscriber / device-driver) — carries `topic` + `payload`;
/// * `type = "resync"` (device-driver) — carries neither;
/// * `type = "device-state"` (trigger) — carries `snapshot` (the canonical device JSON).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DeviceEvent {
    /// Event discriminator (`"mqtt"`, `"resync"`, or the trigger's `"device-state"`).
    #[serde(rename = "type")]
    pub event_type: String,
    /// Topic for an `"mqtt"` event.
    #[serde(default)]
    pub topic: Option<String>,
    /// Payload for an `"mqtt"` event.
    #[serde(default)]
    pub payload: Option<String>,
    /// Canonical device snapshot JSON for a trigger's `"device-state"` event.
    #[serde(default)]
    pub snapshot: Option<serde_json::Value>,
}

impl DeviceEvent {
    /// True for an inbound MQTT message event.
    pub fn is_mqtt(&self) -> bool {
        self.event_type == "mqtt"
    }

    /// True for a resync request (device-driver should re-announce known devices).
    pub fn is_resync(&self) -> bool {
        self.event_type == "resync"
    }

    /// True for a trigger device-state push (read [`Self::snapshot`] for the device JSON).
    pub fn is_device_state(&self) -> bool {
        self.event_type == "device-state"
    }
}

/// Output of a trigger `on_event`: `{ "fire": bool }`. Any other shape is treated
/// by the host as no-fire.
#[derive(Debug, Clone, Copy, Serialize)]
pub struct FireDecision {
    /// Whether the host should fire the trigger.
    pub fire: bool,
}

impl FireDecision {
    /// Fire the trigger.
    pub fn fire() -> Self {
        FireDecision { fire: true }
    }

    /// Do not fire.
    pub fn hold() -> Self {
        FireDecision { fire: false }
    }

    /// Serialize to the `on_event` output JSON string.
    pub fn to_json(&self) -> Result<String, PdkError> {
        serde_json::to_string(self).map_err(PdkError::from)
    }
}

/// One canonical command value inside a [`DriverCommand`]. Mirrors the host
/// `DeviceCommandValue`: a capability `key`, a `kind` discriminator (PascalCase,
/// e.g. `"Toggle"`/`"Enum"`/`"Number"`/`"Text"`/`"OpenEnum"`/`"Color"`) and exactly
/// one populated value member. Read the member matching `kind`.
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverCommandValue {
    /// Canonical capability key (dotted, e.g. `"light.brightness"`).
    pub key: String,
    /// Value-kind discriminator (PascalCase member name).
    pub kind: String,
    #[serde(default)]
    pub bool_value: Option<bool>,
    #[serde(default)]
    pub token_value: Option<String>,
    #[serde(default)]
    pub number_value: Option<f64>,
    #[serde(default)]
    pub text_value: Option<String>,
    /// Canonical colour value (sRGB), as raw JSON when present.
    #[serde(default)]
    pub color_value: Option<serde_json::Value>,
}

/// Input to a device-driver `execute`: the canonical `CanonicalDeviceCommandRequest`
/// wire shape plus the target source id. The guest translates each value to its
/// vendor wire form (e.g. via [`crate::host::mqtt_publish`]).
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DriverCommand {
    /// The target device's source id.
    pub device_source_id: String,
    /// Canonical device type (PascalCase member name, e.g. `"Light"`).
    pub device_type: String,
    /// Ordered canonical capability assignments to apply.
    #[serde(default)]
    pub values: Vec<DriverCommandValue>,
}

/// Parse the typed input from a JSON `String` produced by `#[plugin_fn]`.
///
/// Use this inside an export whose signature is `(input: String) -> FnResult<_>`
/// when you want a typed shape:
///
/// ```ignore
/// #[plugin_fn]
/// pub fn send(input: String) -> FnResult<()> {
///     let n = parse_input::<NotificationInput>(&input)?;
///     // ...
/// }
/// ```
pub fn parse_input<T: serde::de::DeserializeOwned>(input: &str) -> Result<T, PdkError> {
    serde_json::from_str::<T>(input).map_err(|e| PdkError::msg(format!("input parse: {e}")))
}

/// Turn a [`HostError`] into an Extism error carrying an explicit return code,
/// for when you want a specific non-zero code out of a `#[plugin_fn]`.
///
/// Note: you usually do NOT need this. `HostError` implements
/// [`std::error::Error`], so extism-pdk's blanket
/// `impl<E: Into<Error>> From<E> for WithReturnCode<Error>` already lets you
/// `?`-propagate a `HostError` straight out of any `FnResult<_>`. Reach for this
/// only to pin a particular status code.
pub fn host_err(err: HostError, code: i32) -> WithReturnCode<PdkError> {
    WithReturnCode::new(PdkError::msg(err.to_string()), code)
}

/// Convenience: wrap a value into `FnResult::Ok`.
pub fn ok<T>(value: T) -> FnResult<T> {
    Ok(value)
}
