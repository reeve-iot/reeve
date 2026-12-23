use super::Group;
use crate::Call;
use crate::host::Answer;
use serde_json::json;

pub const GROUP: Group = Group {
    operations: &["camera.media_origin"],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    if call.text("sourceId") != "door" {
        return Ok(json!({}));
    }
    Ok(json!({ "origin": {
        "baseUri": "http://camera.example:8080/",
        "snapshotPath": "/snapshot.jpg",
        "headers": { "x-key": "1" },
        "eventClipPathTemplate": "/clips/{eventId}.mp4",
    } }))
}
