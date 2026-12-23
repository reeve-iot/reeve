use super::Group;
use crate::Call;
use crate::host::{Answer, fail};
use serde_json::{Value, json};

pub const GROUP: Group = Group {
    operations: &[],
    facts: "{}",
    call,
};

pub fn execute(call: &Call) -> Answer {
    let inputs = &call.request["inputs"];
    let calls = inputs["calls"].as_array().unwrap();
    let answers: Result<Vec<Value>, _> = calls.iter().map(|asked| ask(call, asked)).collect();
    Ok(json!({ "answers": answers? }))
}

fn ask(call: &Call, asked: &Value) -> Answer {
    let inputs = &call.request["inputs"];
    match call.host.call(
        asked["operation"].as_str().unwrap(),
        asked["request"].clone(),
    ) {
        Ok(answer) => Ok(json!({ "answer": answer })),
        Err(failure) if inputs["raise"] == true => Err(failure),
        Err(failure) if inputs["codes"] == true => {
            Ok(json!({ "code": failure.code, "message": failure.message }))
        }
        Err(failure) => Ok(json!({ "details": failure.details, "message": failure.message })),
    }
}

fn call(call: &Call) -> Answer {
    fail("OPERATION_UNKNOWN", call.operation)
}
