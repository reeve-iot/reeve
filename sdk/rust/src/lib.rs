//! # reeve-plugin-sdk
//!
//! Guest SDK for authoring **WASM plugins** for the [Reeve] home-automation platform,
//! targeting the `reeve:plugin@1.0.0` ABI. It wraps the raw Extism byte-buffer
//! contract in idiomatic Rust: typed host-capability calls returning
//! [`Result`]`<_, `[`HostError`]`>`, a typed [`PluginDescriptor`] builder, and
//! export scaffolding for the workflow-block, notification-sink, http-endpoint,
//! and the host-push worlds (trigger / mqtt-subscriber / device-driver).
//!
//! A Reeve WASM plugin is an [Extism] module. The host links capability host
//! functions under the `extism:host/user` namespace; this SDK declares them with
//! the [`extism_pdk`] `#[host_fn]` macro and decodes the standard response
//! envelope for you.
//!
//! [Reeve]: https://github.com/reeve-iot/reeve
//! [Extism]: https://extism.org
//!
//! ## ABI version policy
//!
//! This crate's **major** tracks the WIT world it targets: SDK `1.x`
//! speaks `reeve:plugin@1.0.0`. The host loads only modules whose
//! `schemaVersion`/`abiVersion` has the current major; bumping the ABI major
//! is a breaking release of this crate. The exact WIT contract-of-record ships at
//! `wit/reeve-plugin.wit` inside this package.
//!
//! ## The worlds
//!
//! * **workflow-block** — export [`describe`](descriptor) + `execute`.
//! * **notification-sink** — export `describe` + `send` + `test`; may use the
//!   gated capabilities (typically [`host::http_fetch`]).
//! * **http-endpoint** — export `describe` + `handle_request`.
//! * **trigger** — export `describe` + `on_event`; the host pushes events
//!   and the guest returns a [`FireDecision`](export::FireDecision).
//! * **mqtt-subscriber** — export `describe` + `on_event`; the host owns
//!   the broker connection (gated by `mqtt.outbound`) and the guest emits canonical state
//!   via the `device_emit_*` imports.
//! * **device-driver** — export `describe` + `on_event` + `execute`;
//!   inbound is the mqtt-subscriber shape, outbound is canonical
//!   [`DriverCommand`](export::DriverCommand) intent the guest translates and
//!   publishes via [`host::mqtt_publish`].
//!
//! Exports are wired with `#[plugin_fn]`. Each export reads the plugin INPUT
//! buffer and writes the OUTPUT buffer; the macro turns an
//! `(input) -> FnResult<output>` Rust fn into the raw Extism export. A
//! [`HostError`] `?`-propagates straight out of any `FnResult` (it implements
//! [`std::error::Error`]).
//!
//! ### Notification-sink skeleton
//!
//! ```ignore
//! use extism_pdk::{plugin_fn, FnResult};
//! use reeve_plugin_sdk::{
//!     descriptor::{ConfigField, PluginDescriptor},
//!     export::{ChannelTestResult, NotificationInput},
//!     host::{self, HttpRequest},
//! };
//! use serde_json::json;
//!
//! #[plugin_fn]
//! pub fn describe() -> FnResult<String> {
//!     let d = PluginDescriptor::notification_sink("My Notifier")
//!         .with_description("Posts notifications to a webhook.")
//!         .with_config_schema(vec![ConfigField::text("url", "Webhook URL", true)])
//!         .with_requested_permissions(["http.outbound"]);
//!     Ok(serde_json::to_string(&d)?)
//! }
//!
//! #[plugin_fn]
//! pub fn send(input: String) -> FnResult<()> {
//!     let n: NotificationInput = serde_json::from_str(&input)?;
//!     let body = json!({ "title": n.title, "message": n.message });
//!     let req = HttpRequest::post("https://hooks.example/notify").json_body(&body)?;
//!     host::http_fetch(&req)?; // HostError ?-propagates as a delivery failure
//!     Ok(())
//! }
//!
//! #[plugin_fn]
//! pub fn test(_: String) -> FnResult<String> {
//!     let req = HttpRequest::post("https://hooks.example/notify")
//!         .json_body(&json!({ "title": "test", "message": "test" }))?;
//!     let result = match host::http_fetch(&req) {
//!         Ok(_) => ChannelTestResult::ok("http"),
//!         Err(e) => ChannelTestResult::failed("http", e.to_string()),
//!     };
//!     Ok(serde_json::to_string(&[result])?)
//! }
//! ```

#![deny(unsafe_op_in_unsafe_fn)]
#![warn(missing_docs)]

pub mod descriptor;
mod envelope;
pub mod error;
pub mod export;
pub mod host;

pub use descriptor::{
    BlockDescriptor, ConfigField, PluginDescriptor, PluginKind, PortDef, SCHEMA_VERSION,
};
pub use envelope::HOST_NAMESPACE;
pub use error::{HostError, HostResult};
pub use export::{
    BlockExecuteInput, BlockExecuteOutput, ChannelTestResult, EndpointRequest, EndpointResponse,
    NotificationInput,
    DeviceEvent, DriverCommand, DriverCommandValue, FireDecision,
};
pub use host::{
    HttpRequest, HttpResponse, Issue, IssueSeverity, LogLevel, RawJson,
    OAuthClientTokenSet,
    DiscoveredProperty, DiscoveredToggleFeature, DiscoveredNumericFeature, DiscoveredEnumFeature,
    DiscoveredTextFeature, DiscoveredColorFeature, DiscoveredSwitchChannel,
};

/// The ABI / WIT world version this SDK targets (`"1.0.0"`).
pub const ABI_VERSION: &str = SCHEMA_VERSION;
