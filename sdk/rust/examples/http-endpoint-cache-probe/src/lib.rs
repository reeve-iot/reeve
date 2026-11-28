//! Test fixture: an http-endpoint whose `handle_request` calls the `cache_set` host import,
//! so a host test can hold a request in flight inside that import.

use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::PluginDescriptor,
    export::EndpointResponse,
    host,
};

#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::http_endpoint("Cache Probe Endpoint (Rust)")
        .with_requested_permissions(["http.endpoints", "cache"]);
    Ok(serde_json::to_string(&descriptor)?)
}

#[plugin_fn]
pub fn handle_request(_input: String) -> FnResult<String> {
    let stored = host::cache_set("http-probe", "v", 0).unwrap_or(false);
    Ok(EndpointResponse::ok(stored.to_string()).to_json()?)
}
