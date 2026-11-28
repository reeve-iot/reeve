//! Typed `PluginDescriptor` model + a small builder.
//!
//! `describe()` must write a `PluginDescriptor` JSON document. The structs here
//! serialize to exactly the camelCase wire shape the host expects (omitting
//! absent optionals), so a plugin author writes Rust values rather than
//! hand-assembling JSON.

use serde::{Deserialize, Serialize};

/// The ABI / WIT world version this SDK targets.
pub const SCHEMA_VERSION: &str = "1.0.0";

/// Which plugin kind a module implements. Serializes to the camelCase wire names
/// (`"block"`, `"notificationSink"`, `"httpEndpoint"`, `"trigger"`,
/// `"mqttSubscriber"`, `"deviceDriver"`); the host maps these by name
/// (case-insensitive).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum PluginKind {
    #[serde(rename = "block")]
    Block,
    #[serde(rename = "notificationSink")]
    NotificationSink,
    #[serde(rename = "httpEndpoint")]
    HttpEndpoint,
    /// Host-PUSH trigger (`on_event` returns a fire-decision).
    #[serde(rename = "trigger")]
    Trigger,
    /// Ingest-only MQTT subscriber (host-managed connection → `on_event`).
    #[serde(rename = "mqttSubscriber")]
    MqttSubscriber,
    /// Full device driver (host-managed inbound MQTT → `on_event`; canonical
    /// outbound commands → `execute`).
    #[serde(rename = "deviceDriver")]
    DeviceDriver,
}

/// One plugin configuration field (drives the install/config UI for non-block
/// kinds). `field_type` is one of `"string" | "secret" | "bool" | "number"`.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConfigField {
    /// Field key.
    pub name: String,
    /// Human-readable label.
    pub label: String,
    /// `"string" | "secret" | "bool" | "number"`.
    #[serde(rename = "type")]
    pub field_type: String,
    /// Whether the field must be provided.
    pub required: bool,
    /// Hide the value in the UI / treat as a secret.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub sensitive: Option<bool>,
    /// Default value (the host config-field contract is string-valued).
    #[serde(skip_serializing_if = "Option::is_none")]
    pub default_value: Option<String>,
    /// Optional help text.
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
}

impl ConfigField {
    /// A required text field.
    pub fn text(name: impl Into<String>, label: impl Into<String>, required: bool) -> Self {
        ConfigField {
            name: name.into(),
            label: label.into(),
            field_type: "string".into(),
            required,
            sensitive: None,
            default_value: None,
            description: None,
        }
    }

    /// A required secret field (value hidden in the UI).
    pub fn secret(name: impl Into<String>, label: impl Into<String>, required: bool) -> Self {
        ConfigField {
            name: name.into(),
            label: label.into(),
            field_type: "secret".into(),
            required,
            sensitive: Some(true),
            default_value: None,
            description: None,
        }
    }

    /// Attach help text (chaining).
    pub fn with_description(mut self, description: impl Into<String>) -> Self {
        self.description = Some(description.into());
        self
    }
}

/// One workflow port definition. `value_type` mirrors the host `PortValueType`
/// name (case-sensitive, version-stable): e.g. `"String"`, `"Number"`,
/// `"Boolean"`, `"Device"`, `"Scene"`.
///
/// A collection is written with its brackets — `"Collection<Device>"`, and
/// `"Collection<Any>"` for a collection of anything; names beginning with
/// `Collection` are reserved. The field is **required**: a port of a type the host cannot parse,
/// or one whose `value_type` is empty, is declined when the plugin loads.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PortDef {
    /// Port key.
    pub name: String,
    /// Human-readable label.
    pub display_name: String,
    /// Case-sensitive port value-type name.
    pub value_type: String,
    /// Whether the port must be supplied / produced.
    pub is_required: bool,
}

impl PortDef {
    /// A required port of the given value-type.
    pub fn required(
        name: impl Into<String>,
        display_name: impl Into<String>,
        value_type: impl Into<String>,
    ) -> Self {
        PortDef {
            name: name.into(),
            display_name: display_name.into(),
            value_type: value_type.into(),
            is_required: true,
        }
    }

    /// An optional port of the given value-type.
    pub fn optional(
        name: impl Into<String>,
        display_name: impl Into<String>,
        value_type: impl Into<String>,
    ) -> Self {
        PortDef {
            is_required: false,
            ..Self::required(name, display_name, value_type)
        }
    }
}

/// Descriptor for one workflow block a module exports.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BlockDescriptor {
    /// Stable, globally unique id. Recommended form `"<vendor>.<category>.<block>"`.
    pub block_type_id: String,
    /// Human-readable name.
    pub display_name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub category: Option<String>,
    /// Input ports.
    pub inputs: Vec<PortDef>,
    /// Output ports.
    pub outputs: Vec<PortDef>,
    /// True when repeated execution with the same inputs is side-effect-free and
    /// produces the same outputs.
    pub is_idempotent: bool,
}

/// Static presentation + behaviour metadata reported by `describe()`.
///
/// Serializes to the exact camelCase wire schema. Build it with
/// [`PluginDescriptor::block`] / [`PluginDescriptor::notification_sink`] and the
/// chaining helpers, or construct the struct directly.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PluginDescriptor {
    /// Always `"1.0.0"` for this SDK (see [`SCHEMA_VERSION`]).
    pub schema_version: String,
    pub kind: PluginKind,
    /// Display name shown in the marketplace / integration UI.
    pub display_name: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub category: Option<String>,
    /// Config schema for non-block kinds (notification sinks etc.).
    #[serde(skip_serializing_if = "Vec::is_empty", default)]
    pub config_schema: Vec<ConfigField>,
    /// Optional echo of the manifest's requested permission codes. When present
    /// the host asserts equality with the signed manifest.
    #[serde(skip_serializing_if = "Vec::is_empty", default)]
    pub requested_permissions: Vec<String>,
    /// Optional echo of the manifest's requested device-type names.
    #[serde(skip_serializing_if = "Vec::is_empty", default)]
    pub requested_device_types: Vec<String>,
    /// Block descriptors — non-empty only when `kind = block`.
    #[serde(skip_serializing_if = "Vec::is_empty", default)]
    pub workflow_blocks: Vec<BlockDescriptor>,
    /// Peer-RPC producer opt-in (`plugins.invoke`): true ⇒ the module also exports `handle_peer_call`
    /// and is peer-callable by other plugins. Defaults to false.
    #[serde(default)]
    pub exposes_peer_call: bool,
}

impl PluginDescriptor {
    /// Start a `kind = block` descriptor with the given blocks.
    pub fn block(display_name: impl Into<String>, blocks: Vec<BlockDescriptor>) -> Self {
        PluginDescriptor {
            schema_version: SCHEMA_VERSION.into(),
            kind: PluginKind::Block,
            display_name: display_name.into(),
            description: None,
            category: None,
            config_schema: Vec::new(),
            requested_permissions: Vec::new(),
            requested_device_types: Vec::new(),
            workflow_blocks: blocks,
            exposes_peer_call: false,
        }
    }

    /// Start a `kind = notificationSink` descriptor.
    pub fn notification_sink(display_name: impl Into<String>) -> Self {
        PluginDescriptor {
            schema_version: SCHEMA_VERSION.into(),
            kind: PluginKind::NotificationSink,
            display_name: display_name.into(),
            description: None,
            category: None,
            config_schema: Vec::new(),
            requested_permissions: Vec::new(),
            requested_device_types: Vec::new(),
            workflow_blocks: Vec::new(),
            exposes_peer_call: false,
        }
    }

    /// Start a `kind = httpEndpoint` descriptor (v1 request/response endpoint plugin).
    pub fn http_endpoint(display_name: impl Into<String>) -> Self {
        Self::of_kind(PluginKind::HttpEndpoint, display_name)
    }

    /// Start a `kind = trigger` descriptor (host-push trigger plugin).
    pub fn trigger(display_name: impl Into<String>) -> Self {
        Self::of_kind(PluginKind::Trigger, display_name)
    }

    /// Start a `kind = mqttSubscriber` descriptor (ingest-only MQTT subscriber).
    pub fn mqtt_subscriber(display_name: impl Into<String>) -> Self {
        Self::of_kind(PluginKind::MqttSubscriber, display_name)
    }

    /// Start a `kind = deviceDriver` descriptor (full device driver).
    pub fn device_driver(display_name: impl Into<String>) -> Self {
        Self::of_kind(PluginKind::DeviceDriver, display_name)
    }

    /// Shared constructor for the non-block, config-schema-bearing kinds.
    fn of_kind(kind: PluginKind, display_name: impl Into<String>) -> Self {
        PluginDescriptor {
            schema_version: SCHEMA_VERSION.into(),
            kind,
            display_name: display_name.into(),
            description: None,
            category: None,
            config_schema: Vec::new(),
            requested_permissions: Vec::new(),
            requested_device_types: Vec::new(),
            workflow_blocks: Vec::new(),
            exposes_peer_call: false,
        }
    }

    /// Mark this descriptor as peer-callable: the module also exports `handle_peer_call`, and other plugins
    /// holding `plugins.invoke` may call it. The payload/reply contract is yours to define between plugins.
    pub fn expose_peer_call(mut self) -> Self {
        self.exposes_peer_call = true;
        self
    }

    /// Set the description (chaining).
    pub fn with_description(mut self, description: impl Into<String>) -> Self {
        self.description = Some(description.into());
        self
    }

    /// Set the category (chaining).
    pub fn with_category(mut self, category: impl Into<String>) -> Self {
        self.category = Some(category.into());
        self
    }

    /// Set the config schema (chaining).
    pub fn with_config_schema(mut self, fields: Vec<ConfigField>) -> Self {
        self.config_schema = fields;
        self
    }

    /// Set the requested permission codes (chaining). Must equal the signed
    /// manifest's permissions when present.
    pub fn with_requested_permissions<I, S>(mut self, codes: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.requested_permissions = codes.into_iter().map(Into::into).collect();
        self
    }

    /// Set the requested device-type names (chaining).
    pub fn with_requested_device_types<I, S>(mut self, types: I) -> Self
    where
        I: IntoIterator<Item = S>,
        S: Into<String>,
    {
        self.requested_device_types = types.into_iter().map(Into::into).collect();
        self
    }
}
