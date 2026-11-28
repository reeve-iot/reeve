//! Reeve WASM plugin SDK example — Rust peer-RPC PRODUCER.
//!
//! A notification-sink that ALSO opts into the peer-RPC producer side: it exports `handle_peer_call`
//! and its `describe()` sets `exposesPeerCall`, so another plugin holding `plugins.invoke` can call it
//! by plugin type id and get a string reply. The payload/reply are an OPAQUE contract between the two
//! plugins — here the producer echoes a small JSON describing the caller and the request payload.
//!
//! Wire contract (the `reeve:plugin@1.0.0` notification-sink world + optional handle-peer-call export):
//!   describe        (export): output = PluginDescriptor (kind=notificationSink, exposesPeerCall=true)
//!   send / test     (export): notification-sink surface (minimal here)
//!   handle_peer_call(export): input = { "callerPluginTypeId", "callerInstanceId", "payload" }
//!                             output = the reply string
//!
//! Build:
//!   cargo build --release --target wasm32-unknown-unknown
//! → target/wasm32-unknown-unknown/release/reeve_example_peer_service.wasm
//! (copy to backend/tests/Fixtures/wasm/peer-service.wasm to enable the peer-RPC e2e fixture.)

use extism_pdk::{plugin_fn, FnResult};
use reeve_plugin_sdk::{
    descriptor::PluginDescriptor,
    export::{ChannelTestResult, PeerCallInput},
};
use serde_json::json;

/// Static metadata. `expose_peer_call()` flips the opt-in so the host advertises this instance as a peer.
#[plugin_fn]
pub fn describe() -> FnResult<String> {
    let descriptor = PluginDescriptor::notification_sink("Peer Service (Rust)")
        .with_description("Notification sink that also answers peer calls (peer-RPC producer example).")
        .with_category("notification")
        .expose_peer_call();

    Ok(serde_json::to_string(&descriptor)?)
}

/// Minimal notification-sink surface — this fixture's point is the peer-call producer side.
#[plugin_fn]
pub fn send(_input: String) -> FnResult<()> {
    Ok(())
}

#[plugin_fn]
pub fn test(_input: String) -> FnResult<String> {
    Ok(serde_json::to_string(&[ChannelTestResult::ok("peer-service")])?)
}

/// Peer-RPC producer side: answer one peer call. Echo a reply derived from the caller identity + payload.
#[plugin_fn]
pub fn handle_peer_call(input: String) -> FnResult<String> {
    let call: PeerCallInput = serde_json::from_str(&input)?;
    let reply = json!({
        "from": "peer-service",
        "calledBy": call.caller_plugin_type_id,
        "echo": call.payload,
    });
    Ok(serde_json::to_string(&reply)?)
}
