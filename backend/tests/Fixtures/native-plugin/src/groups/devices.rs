use super::Group;
use crate::Call;
use crate::host::{Answer, fail};
use serde_json::Value;

pub const GROUP: Group = Group {
    operations: &["feed.event"],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    let (state, typed) = (&call.request["state"], &call.request["typed"]);
    if let Some(source) = state["sourceId"].as_str() {
        let json = state["stateJson"].as_str().unwrap_or_default();
        call.host.log(2, &format!("State of {source}: {json}"));
        if source == "broken" {
            return fail("INVALID_OPERATION", "The state is refused.");
        }
    } else {
        let (kind, source) = (word(&typed["deviceType"]), word(&typed["sourceId"]));
        let properties = &typed["properties"];
        call.host.log(2, &format!("{kind} {source}: {properties}"));
    }
    Ok(Value::Null)
}

fn word(value: &Value) -> &str {
    value.as_str().unwrap_or_default()
}
