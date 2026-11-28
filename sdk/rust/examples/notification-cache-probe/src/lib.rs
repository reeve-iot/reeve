use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::PluginDescriptor,
    export::ChannelTestResult,
    host, HostError,
};

#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::notification_sink("Cache Probe")
        .with_description("Round-trips a value through the distributed cache capability.")
        .with_category("notification")
        .with_requested_permissions(["cache"]);
    Ok(serde_json::to_string(&descriptor)?)
}

#[plugin_fn]
pub fn send(_input: String) -> FnResult<()> {
    Ok(())
}

#[plugin_fn]
pub fn test(_input: String) -> FnResult<String> {
    let result = match round_trip() {
        Ok(value) => ChannelTestResult::ok(format!("cache:{value}")),
        Err(e) => ChannelTestResult::failed("cache", e.to_string()),
    };
    Ok(serde_json::to_string(&[result])?)
}

fn round_trip() -> Result<String, HostError> {
    host::cache_set("probe", "42", 0)?;
    Ok(host::cache_get("probe")?.unwrap_or_default())
}
