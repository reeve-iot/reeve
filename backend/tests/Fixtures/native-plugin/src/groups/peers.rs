use super::{Group, cameras};
use crate::Call;
use crate::host::{Answer, Host, fail};
use serde_json::{Value, json};
use std::sync::Mutex;

const PEER: &str = "44444444-4444-4444-4444-444444444444";

static STATE: Mutex<Value> = Mutex::new(Value::Null);

pub const GROUP: Group = Group {
    operations: &["peer.call", "drain.capture", "drain.restore"],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    match call.operation {
        "peer.call" => peer(call),
        "drain.capture" => capture(),
        _ => restore(&call.request["state"]),
    }
}

fn peer(call: &Call) -> Answer {
    let payload = call.text("payload");
    if let Some(peer) = payload.strip_prefix("ask:") {
        return Ok(json!({ "result": ask(call.host, peer) }));
    }
    match payload {
        "refuse" => fail("PEER_FAILED", "Not today."),
        "broken" => fail("INVALID_OPERATION", "The answer is lost."),
        "onward" => invoke(
            call.host,
            json!({ "pluginTypeId": "next", "payload": "from a call" }),
        ),
        "own time" => invoke(
            call.instance().host,
            json!({ "pluginTypeId": "next", "payload": "from the instance" }),
        ),
        "one of them" => invoke(
            call.host,
            json!({ "pluginTypeId": "next", "payload": "for one", "instanceId": PEER }),
        ),
        "list" => list(call.host),
        "signal" => {
            cameras::signal_last(
                call.instance().host,
                json!({ "kind": "End", "reason": "on its own", "endReason": "HungUp" }),
            )?;
            Ok(json!({ "result": "signalled" }))
        }
        _ => {
            let (plugin, instance) = (
                call.text("callerPluginTypeId"),
                call.text("callerInstanceId"),
            );
            Ok(json!({ "result": format!("{plugin}|{instance}|{payload}") }))
        }
    }
}

fn invoke(host: Host, request: Value) -> Answer {
    host.call("peers.invoke", request)
}

fn ask(host: Host, peer: &str) -> String {
    match invoke(host, json!({ "pluginTypeId": peer, "payload": "asked" })) {
        Ok(answer) => answer["result"].as_str().unwrap_or_default().into(),
        Err(failure) => match failure.details {
            Some(details) => format!("{} {} {details}", failure.code, failure.message),
            None => format!("{} {}", failure.code, failure.message),
        },
    }
}

fn list(host: Host) -> Answer {
    let answer = host.call("peers.list", json!({}))?;
    let peers = answer["peers"].as_array().expect("the peers");
    let names: Vec<_> = peers
        .iter()
        .map(|peer| {
            format!(
                "{}={}",
                peer["pluginTypeId"].as_str().unwrap_or_default(),
                peer["instanceId"].as_str().unwrap_or_default()
            )
        })
        .collect();
    Ok(json!({ "result": names.join(",") }))
}

fn capture() -> Answer {
    let state = STATE.lock().unwrap().clone();
    if state == "/g==" {
        return fail("INVALID_OPERATION", "The state is lost.");
    }
    Ok(json!({ "state": state }))
}

fn restore(state: &Value) -> Answer {
    if state == "/w==" {
        return fail("INVALID_ARGUMENT", "The state is of another version.");
    }
    *STATE.lock().unwrap() = state.clone();
    Ok(Value::Null)
}
