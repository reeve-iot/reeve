use super::Group;
use crate::Call;
use crate::host::{Answer, fail};
use serde_json::{Value, json};
use std::sync::Mutex;

pub const GROUP: Group = Group {
    operations: &["alert.subscribe", "alert.deliver", "alert.unsubscribe"],
    facts: "{}",
    call,
};

static FAREWELL: Mutex<Option<Value>> = Mutex::new(None);

fn call(call: &Call) -> Answer {
    match call.operation {
        "alert.subscribe" => subscribe(call),
        "alert.deliver" => deliver(call),
        _ => unsubscribe(call),
    }
}

fn subscribe(call: &Call) -> Answer {
    match call.text("subscriber") {
        "NativePluginTwin.TwinFailingAlertSubscriber" => {
            call.host.log(2, "failing");
            broken("operation", "the subscriber does not start")
        }
        "NativePluginTwin.TwinPanickingAlertSubscriber" => panic!("the subscriber broke"),
        _ => ask(call, "subscribed"),
    }
}

fn deliver(call: &Call) -> Answer {
    let alert = &call.request["alert"];
    let message = text(alert, "message");
    match text(alert, "code") {
        "record" => record(call, alert),
        "ask" => ask(call, message),
        "audit" => audit(call, message),
        "wait" => wait(call, message),
        "fail" => broken(text(alert, "severity"), message),
        _ => {
            *FAREWELL.lock().unwrap() = Some(alert.clone());
            Ok(Value::Null)
        }
    }
}

fn unsubscribe(call: &Call) -> Answer {
    call.host.log(2, "unsubscribed");
    match FAREWELL.lock().unwrap().take() {
        Some(alert) => broken(text(&alert, "severity"), text(&alert, "message")),
        None => Ok(Value::Null),
    }
}

fn record(call: &Call, alert: &Value) -> Answer {
    let members = json!({
        "issueId": alert["issueId"],
        "pluginInstanceId": alert["pluginInstanceId"],
        "code": alert["code"],
        "severity": alert["severity"],
        "message": alert["message"],
        "fixHint": alert["fixHint"],
        "repairFlowId": alert["repairFlowId"],
        "raisedAtUtc": alert["raisedAtUtc"],
    });
    call.host.log(2, &members.to_string());
    Ok(Value::Null)
}

fn ask(call: &Call, message: &str) -> Answer {
    let info = call.host.call("host.info", json!({}))?;
    let permissions: Vec<_> = info["grantedPermissions"]
        .as_array()
        .unwrap()
        .iter()
        .filter_map(Value::as_str)
        .collect();
    call.host
        .log(2, &format!("{message} with {}", permissions.join(", ")));
    Ok(Value::Null)
}

fn audit(call: &Call, actions: &str) -> Answer {
    for action in actions.split(' ') {
        call.host.call(
            "audit.write",
            json!({ "action": action, "entityType": "alert" }),
        )?;
    }
    Ok(Value::Null)
}

fn wait(call: &Call, name: &str) -> Answer {
    call.host.log(2, &format!("waiting: {name}"));
    call.host.wait_until_cancelled(i32::MAX);
    if name.starts_with("told") {
        call.host.log(2, &format!("given up: {name}"));
    }
    fail("CANCELLED", "The delivery was given up.")
}

fn broken(kind: &str, message: &str) -> Answer {
    let code = match kind {
        "operation" => "INVALID_OPERATION",
        "argument" => "INVALID_ARGUMENT",
        "unsupported" => "NOT_SUPPORTED",
        "panic" => panic!("{message}"),
        _ => "OUT_OF_PAPER",
    };
    fail(code, message)
}

fn text<'a>(alert: &'a Value, member: &str) -> &'a str {
    alert[member].as_str().unwrap_or_default()
}
