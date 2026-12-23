use super::Group;
use crate::Call;
use crate::host::{Answer, Failure, fail};
use serde_json::{Value, json};
use std::sync::{Barrier, OnceLock};
use std::thread;

pub const GROUP: Group = Group {
    operations: &["block.execute"],
    facts: "{}",
    call,
};

static BARRIER: OnceLock<Barrier> = OnceLock::new();

fn call(call: &Call) -> Answer {
    let outputs = match call.text("blockTypeId") {
        "block.echo" => call.request["inputs"].clone(),
        "block.run" => describe(call),
        "block.outputs" => return outputs(call),
        "block.fail" => return broken(call),
        "block.secret" => secret(call)?,
        "block.wait" => wait(call),
        "block.meet" => meet(call),
        "script.call" => super::script::execute(call)?,
        other => return fail("NOT_SUPPORTED", other),
    };
    Ok(json!({ "outputs": outputs }))
}

fn input<'a>(call: &'a Call, name: &str) -> &'a Value {
    &call.request["inputs"][name]
}

fn text<'a>(call: &'a Call, name: &str) -> &'a str {
    input(call, name).as_str().unwrap_or_default()
}

fn describe(call: &Call) -> Value {
    let run = &call.request;
    json!({
        "nodeId": run["nodeId"],
        "executionId": run["executionId"],
        "userId": run["userId"],
        "declaredOutputs": run["declaredOutputs"],
        "year": call.text("hostTime")[..4].parse::<i32>().unwrap(),
    })
}

fn outputs(call: &Call) -> Answer {
    match text(call, "mode") {
        "typed" => Ok(json!({ "outputs": {
            "text": "grün \"1\"\n", "count": 7, "ratio": 2.5, "whole": 100, "flag": true, "nothing": null,
            "at": "2026-01-02T03:04:05+02:00", "id": "0b1f2a3c-1111-2222-3333-444455556666",
            "list": [1, null, "a"], "map": { "Deep": [true] },
        } })),
        "uncarried" => failed(
            "The output 'bad' holds a value of type System.Action that cannot be carried as JSON.",
            json!({ "output": "bad", "exceptionType": "Action" }),
        ),
        "list" => Ok(json!([1])),
        "empty" => Ok(json!({})),
        _ => Ok(Value::Null),
    }
}

fn broken(call: &Call) -> Answer {
    let message = text(call, "message");
    match text(call, "kind") {
        "Panic" => panic!("{message}"),
        "Plain" => fail(text(call, "code"), message),
        "Unreadable" => failed(message, json!({ "kind": "Strange" })),
        kind => failed(
            message,
            json!({ "kind": kind, "workflowCode": input(call, "code"), "exceptionType": input(call, "type") }),
        ),
    }
}

fn failed(message: &str, details: Value) -> Answer {
    Err(Failure {
        code: "FAILED".into(),
        message: message.into(),
        details: Some(details),
    })
}

fn secret(call: &Call) -> Answer {
    let host = call.host;
    let request = json!({ "input": text(call, "input"), "value": input(call, "headers") });
    let times = if input(call, "twice") == true { 2 } else { 1 };
    let reveals: Vec<_> = (0..times)
        .map(|_| {
            let request = request.clone();
            thread::spawn(move || host.call("block.secret", request))
        })
        .collect();
    let revealed: Result<Vec<Value>, Failure> = reveals
        .into_iter()
        .map(|reveal| {
            reveal
                .join()
                .unwrap()
                .map(|answer| answer["values"].clone())
        })
        .collect();
    match revealed {
        Ok(values) => Ok(json!({ "values": values })),
        Err(failure) if input(call, "raise") == true => Err(failure),
        Err(failure) => Ok(json!({
            "message": failure.message,
            "workflowCode": failure.details.map(|details| details["workflowCode"].clone()),
        })),
    }
}

fn wait(call: &Call) -> Value {
    call.host.log(2, "waiting");
    while input(call, "forever") == true {
        thread::park();
    }
    let given_up = call.host.wait_until_cancelled(i32::MAX);
    if input(call, "log") == true {
        call.host.log(2, &format!("given up: {given_up}"));
    }
    json!({ "late": true })
}

fn meet(call: &Call) -> Value {
    call.host.log(2, "arrived");
    let count = input(call, "count").as_u64().unwrap() as usize;
    BARRIER.get_or_init(|| Barrier::new(count)).wait();
    json!({ "met": true })
}
