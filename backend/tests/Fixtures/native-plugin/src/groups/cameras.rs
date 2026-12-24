use super::Group;
use crate::Call;
use crate::host::{Answer, Host, fail};
use serde_json::{Value, json};
use std::sync::Mutex;
use std::sync::mpsc::channel;

const OTHER_SESSION: &str = "55555555-5555-5555-5555-555555555555";

static LAST_SESSION: Mutex<Value> = Mutex::new(Value::Null);

pub const GROUP: Group = Group {
    operations: &[
        "camera.media_origin",
        "camera.plane_ingest",
        "camera.can_negotiate",
        "camera.session_open",
        "camera.session_signal",
        "camera.session_close",
    ],
    facts: "{}",
    call,
};

pub fn signal_last(host: Host, signal: Value) -> Answer {
    raise(host, &LAST_SESSION.lock().unwrap().clone(), signal)
}

fn call(call: &Call) -> Answer {
    let source = call.text("sourceId");
    match call.operation {
        "camera.media_origin" => media_origin(source),
        "camera.plane_ingest" => plane_ingest(source),
        "camera.can_negotiate" if source == "broken" => broken(),
        "camera.can_negotiate" => Ok(json!({ "canNegotiate": source == "door" })),
        "camera.session_open" => open(call, source),
        "camera.session_signal" => signal(call),
        _ => close(call),
    }
}

fn media_origin(source: &str) -> Answer {
    if source != "door" {
        return Ok(json!({}));
    }
    Ok(json!({ "origin": {
        "baseUri": "https://camera.example:8080/",
        "snapshotPath": "/snapshot.jpg",
        "headers": { "x-key": "1" },
        "eventClipPathTemplate": "/clips/{eventId}.mp4",
    } }))
}

fn plane_ingest(source: &str) -> Answer {
    match source {
        "locked" => Ok(json!({ "ingest": {
            "kind": "Pull",
            "address": "rtsp://camera.example:554/live?x=1",
            "username": "viewer",
            "password": "p@ss",
        } })),
        "open" => {
            Ok(json!({ "ingest": { "kind": "Pull", "address": "rtsp://camera.example/open" } }))
        }
        "negotiated" => Ok(json!({ "ingest": { "kind": "HostNegotiated" } })),
        "no address" => Ok(json!({ "ingest": { "kind": "Pull" } })),
        "broken" => broken(),
        _ => Ok(json!({})),
    }
}

fn open(call: &Call, source: &str) -> Answer {
    let session = &call.request["sessionId"];
    if let Some(reason) = source.strip_prefix("refuse:") {
        return Ok(json!({ "opened": false, "reason": reason, "detail": "Ask the camera." }));
    }
    match source {
        "wordy" => {
            return Ok(json!({ "opened": false, "reason": "Busy", "detail": "x".repeat(100_000) }));
        }
        "unsupported" => return Ok(json!({ "opened": false, "reason": "Unsupported" })),
        "broken" => return broken(),
        "early" => {
            raise(
                call.host,
                session,
                json!({ "kind": "Offer", "sdp": "v=0 early" }),
            )?;
            raise(
                call.host,
                session,
                json!({ "kind": "Candidate", "candidate": "candidate:1", "sdpMid": "0", "sdpMLineIndex": 0 }),
            )?;
        }
        "slow" => {
            tell(call.instance().host, "opening")?;
        }
        _ => {}
    }
    *LAST_SESSION.lock().unwrap() = session.clone();
    Ok(json!({ "opened": true }))
}

fn signal(call: &Call) -> Answer {
    let session = &call.request["sessionId"];
    let signal = &call.request["signal"];
    match signal["reason"].as_str() {
        Some("broken") => broken(),
        Some("burst") => burst(call.host, session),
        Some("stray") => raise(call.host, &json!(OTHER_SESSION), signal.clone()),
        _ => raise(call.host, session, signal.clone()),
    }
}

fn burst(host: Host, session: &Value) -> Answer {
    let (sender, receiver) = channel();
    for number in 0..50 {
        let sender = sender.clone();
        let signal = json!({ "kind": "Candidate", "candidate": format!("candidate:{number}") });
        host.call_async(
            "camera.signal",
            json!({ "sessionId": session, "signal": signal }),
            move |answer| sender.send(answer).unwrap(),
        );
    }
    receiver.iter().take(50).collect::<Result<Vec<_>, _>>()?;
    Ok(Value::Null)
}

fn close(call: &Call) -> Answer {
    raise(
        call.host,
        &call.request["sessionId"],
        json!({ "kind": "End", "reason": "after the close" }),
    )?;
    tell(call.host, "closed")
}

fn raise(host: Host, session: &Value, signal: Value) -> Answer {
    host.call(
        "camera.signal",
        json!({ "sessionId": session, "signal": signal }),
    )
}

fn tell(host: Host, code: &str) -> Answer {
    host.call("device.removed", json!({ "sourceId": code }))
}

fn broken() -> Answer {
    fail("INVALID_OPERATION", "The camera is broken.")
}
