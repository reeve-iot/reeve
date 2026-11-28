//! Reeve WASM plugin SDK example — Rust http-endpoint "path echo".
//!
//! A polyglot, sandboxed request/response endpoint plugin mounted at its
//! host-prefixed route (`api/plugins/{pluginTypeId}/...`) and gated by the
//! `http.endpoints` permission. On `handle_request` it echoes the inbound method
//! and path back as a tiny JSON body. (Rust is the reference SDK.)
//!
//! Wire contract (the `reeve:plugin@1.0.0` http-endpoint world):
//!
//!   describe       (export): output = a PluginDescriptor (kind = httpEndpoint)
//!   handle_request (export): input  = { "method","path","query"?,"headers":{},"body"? }
//!                            output = { "status","headers":{},"body"? }
//!
//! Build:
//!   cargo build --release --target wasm32-unknown-unknown
//! → target/wasm32-unknown-unknown/release/reeve_example_http_endpoint.wasm

use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::PluginDescriptor,
    export::{EndpointRequest, EndpointResponse},
};

/// Report static metadata. The `http.endpoints` permission mounts this plugin's route.
#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::http_endpoint("Path Echo Endpoint")
        .with_description("Echoes the inbound request path (Rust WASM SDK example).")
        .with_category("endpoint")
        .with_requested_permissions(["http.endpoints"]);

    Ok(serde_json::to_string(&descriptor)?)
}

/// Handle one inbound HTTP request: echo method + path back as JSON.
#[plugin_fn]
pub fn handle_request(input: String) -> FnResult<String> {
    let request: EndpointRequest = serde_json::from_str(&input)?;

    let body = serde_json::json!({
        "method": request.method,
        "path": request.path,
    })
    .to_string();

    let response = EndpointResponse::ok(body)
        .with_header("content-type", "application/json")
        .with_header("x-echo-path", request.path);

    Ok(response.to_json()?)
}
