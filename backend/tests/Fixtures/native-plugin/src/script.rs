use serde_json::{Value, json};

use crate::reeve::{Failure, Host, Reply};

pub fn execute(host: Host, request: &str, reply: Reply) {
    let run: Value = serde_json::from_str(request).unwrap();
    let raise = run["inputs"]["raise"] == json!(true);
    let calls = run["inputs"]["calls"].as_array().unwrap();
    let answers: Result<Vec<Value>, Failure> =
        calls.iter().map(|call| ask(host, call, raise)).collect();
    match answers {
        Ok(answers) => reply.ok(json!({ "outputs": { "answers": answers } }).to_string()),
        Err(failure) => reply.fail(
            &failure.code,
            &failure.message,
            failure
                .details
                .map(|details| details.to_string())
                .as_deref(),
        ),
    }
}

fn ask(host: Host, call: &Value, raise: bool) -> Result<Value, Failure> {
    let operation = call["operation"].as_str().unwrap();
    match host.call(operation, call["request"].as_str().unwrap()) {
        Ok(answer) if raise => allowed(operation, &answer).map(|()| json!({ "answer": answer })),
        Ok(answer) => Ok(json!({ "answer": answer })),
        Err(failure) if raise => Err(failure),
        Err(failure) => Ok(
            json!({ "code": failure.code, "message": failure.message, "details": failure.details }),
        ),
    }
}

fn allowed(operation: &str, answer: &str) -> Result<(), Failure> {
    let answer: Value = serde_json::from_str(answer).unwrap();
    if operation != "script.http_check" || answer["allowed"] == json!(true) {
        return Ok(());
    }
    Err(Failure {
        code: "FAILED".to_owned(),
        message: answer["reason"].as_str().unwrap().to_owned(),
        details: Some(
            json!({ "kind": "Other", "exceptionType": "PluginEgressNotAllowedException" }),
        ),
    })
}
