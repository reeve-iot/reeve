use super::{Group, storage};
use crate::host::{Answer, Failure, fail};
use crate::{Call, rules};
use serde_json::{Value, json};

pub const GROUP: Group = Group {
    operations: &["http.request"],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    if call.text("path") == "/broken" {
        return fail("INVALID_OPERATION", "The page is broken.");
    }
    if let Some(operation) = call.text("path").strip_prefix("/host/") {
        return Ok(relay(call, operation));
    }
    if let Some(case) = call.text("path").strip_prefix("/storage/") {
        return Ok(answered(storage::play(case, call.host)));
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

fn relay(call: &Call, operation: &str) -> Value {
    let request = serde_json::from_str(call.text("body")).expect("a request");
    answered(
        call.host
            .call(operation, request)
            .map(|answer| answer.to_string()),
    )
}

fn answered(answer: Result<String, Failure>) -> Value {
    match answer {
        Ok(body) => json!({ "status": 200, "headers": {}, "body": body }),
        Err(failure) => json!({
            "status": 500,
            "headers": {},
            "body": format!("{}: {}", failure.code, failure.message),
        }),
    }
}
