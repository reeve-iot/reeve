use super::Group;
use crate::host::{Answer, fail};
use crate::{Call, rules};
use serde_json::json;

pub const GROUP: Group = Group {
    operations: &["http.request"],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    if call.text("path") == "/broken" {
        return fail("INVALID_OPERATION", "The page is broken.");
    }
    if let Some(rule) = call.text("path").strip_prefix("/rules/") {
        return Ok(
            json!({ "status": 200, "headers": {}, "body": rules::check(rule, call).to_string() }),
        );
    }
    Ok(
        json!({ "status": 200, "headers": { "x-method": call.text("method") }, "body": call.request["body"] }),
    )
}
