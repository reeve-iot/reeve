use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::PluginDescriptor,
    export::{EndpointRequest, EndpointResponse},
    host::{self, DiscoveredSwitchChannel},
};

const SOURCE_ID: &str = "endpoint-switch-1";

#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::http_endpoint("Switch Endpoint (Rust)")
        .with_description("Reports an on/off switch posted to its endpoint as a canonical device (Rust WASM SDK example).")
        .with_category("endpoint")
        .with_requested_permissions(["http.endpoints"]);

    Ok(serde_json::to_string(&descriptor)?)
}

#[plugin_fn]
pub fn handle_request(input: String) -> FnResult<String> {
    let request: EndpointRequest = serde_json::from_str(&input)?;

    if !request.method.eq_ignore_ascii_case("POST") || request.path.trim_matches('/') != "switch" {
        return Ok(EndpointResponse::new(404).to_json()?);
    }

    let is_on = match request.body.unwrap_or_default().trim().to_ascii_uppercase().as_str() {
        "ON" => true,
        "OFF" => false,
        _ => return Ok(EndpointResponse::new(400).to_json()?),
    };

    announce()?;
    let state = serde_json::json!({ "type": "Switch", "channels": [{ "index": 1, "isOn": is_on }] }).to_string();
    host::device_emit_state(SOURCE_ID, &state)?;
    host::device_emit_availability(SOURCE_ID, true)?;

    Ok(EndpointResponse::new(204).to_json()?)
}

fn announce() -> FnResult<()> {
    let features = serde_json::json!({
        "channels": [ DiscoveredSwitchChannel {
            index: 1,
            name: "Switch".to_string(),
            state_key: "state".to_string(),
            is_controllable: false,
        } ],
    });
    host::device_emit_discovered("switch", SOURCE_ID, Some("Endpoint Switch 1"), None, features)?;
    Ok(())
}
