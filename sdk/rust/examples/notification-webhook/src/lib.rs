//! Reeve WASM plugin SDK example — Rust notification-sink "HTTP webhook".
//!
//! A polyglot, sandboxed notification integration: on `send` it POSTs the
//! notification to a webhook via the capability-gated `http_fetch` host import
//! (granted by the `http.outbound` permission). Rust is the reference SDK; this is
//! the canonical notification-sink example, written against `reeve-plugin-sdk`.
//!
//! Wire contract (the `reeve:plugin@1.0.0` notification-sink world):
//!
//!   describe (export): output = a PluginDescriptor (kind = notificationSink)
//!   send     (export): input  = { "title", "message", "level"?, "userId"? }
//!                      success -> Ok ; failure -> Extism error
//!   test     (export): output = [ { "channelName", "success", "errorMessage"? } ]
//!
//! Build:
//!   cargo build --release --target wasm32-unknown-unknown
//! → target/wasm32-unknown-unknown/release/reeve_example_notification_webhook.wasm

use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::{ConfigField, PluginDescriptor},
    export::{ChannelTestResult, NotificationInput},
    host::{self, HttpRequest},
    HostError,
};
use serde_json::json;

/// The webhook URL used when the instance config carries no `url`; a fixed host the
/// e2e SSRF policy / stub egress recognises.
const WEBHOOK_URL: &str = "https://hooks.reeve.test/notify";

/// Report static metadata + config schema. Called once at instance start.
#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::notification_sink("HTTP Webhook Notifier")
        .with_description("Delivers notifications to an HTTP webhook (Rust WASM SDK example).")
        .with_category("notification")
        .with_config_schema(vec![ConfigField::text("url", "Webhook URL", true)])
        .with_requested_permissions(["http.outbound"]);

    Ok(serde_json::to_string(&descriptor)?)
}

/// Deliver one notification by POSTing it to the webhook. A delivery failure is
/// surfaced as an Extism error (the `HostError` `?`-propagates), recorded as the
/// failure reason — including a `[permission-code]` suffix when the host denied
/// `http.outbound`.
#[plugin_fn]
pub fn send(input: String) -> FnResult<()> {
    let notification: NotificationInput = serde_json::from_str(&input)?;

    post_notification(&notification.title, &notification.message)?;
    Ok(())
}

/// Test delivery across the plugin's channels.
#[plugin_fn]
pub fn test(_input: String) -> FnResult<String> {
    let result = match post_notification("test", "test") {
        Ok(_) => ChannelTestResult::ok("http"),
        Err(e) => ChannelTestResult::failed("http", e.to_string()),
    };
    Ok(serde_json::to_string(&[result])?)
}

/// POST `{title, message}` as JSON to the webhook via the gated capability.
fn post_notification(title: &str, message: &str) -> Result<(), HostError> {
    let body = json!({ "title": title, "message": message });
    let url = extism_pdk::config::get("url")
        .ok()
        .flatten()
        .filter(|configured| !configured.is_empty())
        .unwrap_or_else(|| WEBHOOK_URL.to_string());
    let request = HttpRequest::post(&url)
        .json_body(&body)?
        .timeout_ms(10_000);

    let response = host::http_fetch(&request)?;
    if response.is_success() {
        Ok(())
    } else {
        Err(HostError::HostError {
            message: Some(format!("webhook returned HTTP {}", response.status)),
        })
    }
}
