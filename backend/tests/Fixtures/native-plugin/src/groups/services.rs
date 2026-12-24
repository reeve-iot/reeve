use super::Group;
use crate::Call;
use crate::host::Answer;
use serde_json::json;

pub const GROUP: Group = Group {
    operations: &["connection.lost"],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    call.host
        .log(2, &format!("Lost {}", call.text("resourceId")));
    Ok(json!({}))
}
