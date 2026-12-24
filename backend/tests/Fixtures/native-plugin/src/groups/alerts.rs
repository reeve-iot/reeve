use super::Group;
use crate::Call;
use crate::host::{Answer, Host, fail};
use serde_json::{Value, json};
use std::collections::HashMap;
use std::sync::Mutex;
use std::thread::{self, JoinHandle};

pub const GROUP: Group = Group {
    operations: &["alert.subscribe", "alert.deliver", "alert.unsubscribe"],
    facts: "{}",
    call,
};

struct Subscription {
    host: Host,
    farewell: Option<Value>,
    watching: Option<JoinHandle<()>>,
}

static OPEN: Mutex<Option<HashMap<String, Subscription>>> = Mutex::new(None);
static ENDED: Mutex<Option<Host>> = Mutex::new(None);

fn open<T>(work: impl FnOnce(&mut HashMap<String, Subscription>) -> T) -> T {
    work(OPEN.lock().unwrap().get_or_insert_default())
}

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
            *ENDED.lock().unwrap() = Some(call.host);
            broken("operation", "the subscriber does not start")
        }
        "NativePluginTwin.TwinPanickingAlertSubscriber" => panic!("the subscriber broke"),
        _ => {
            let subscription = Subscription {
                host: call.host,
                farewell: None,
                watching: None,
            };
            open(|all| all.insert(call.text("subscriptionId").into(), subscription));
            ask(call, "subscribed")
        }
    }
}

fn deliver(call: &Call) -> Answer {
    let alert = &call.request["alert"];
    let message = text(alert, "message");
    let id = call.text("subscriptionId");
    let Some(host) = open(|all| all.get(id).map(|one| one.host)) else {
        return fail("NOT_FOUND", format!("There is no subscription {id}."));
    };
    match text(alert, "code") {
        "record" => record(call, alert),
        "ask" => ask(call, message),
        "audit" => audit(call, message),
        "wait" => wait(call, message),
        "later" => {
            later(host, message.split(' ').rev().map(str::to_owned).collect());
            Ok(Value::Null)
        }
        "watch" => {
            let watching = thread::spawn(move || watch(host));
            open(|all| all.get_mut(id).unwrap().watching = Some(watching));
            Ok(Value::Null)
        }
        "ended" => ENDED
            .lock()
            .unwrap()
            .take()
            .unwrap()
            .call("host.info", json!({})),
        "fail" => broken(text(alert, "severity"), message),
        _ => {
            open(|all| all.get_mut(id).unwrap().farewell = Some(alert.clone()));
            Ok(Value::Null)
        }
    }
}

fn unsubscribe(call: &Call) -> Answer {
    let id = call.text("subscriptionId");
    let Some(subscription) = open(|all| all.remove(id)) else {
        return fail("NOT_FOUND", format!("There is no subscription {id}."));
    };
    if let Some(watching) = subscription.watching {
        watching.join().unwrap();
    }
    *ENDED.lock().unwrap() = Some(subscription.host);
    call.host.log(2, "unsubscribed");
    match subscription.farewell {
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

fn later(host: Host, mut actions: Vec<String>) {
    match actions.pop() {
        Some(action) => host.call_async(
            "audit.write",
            json!({ "action": action, "entityType": "alert" }),
            move |answer| {
                if answer.is_ok() {
                    later(host, actions);
                }
            },
        ),
        None => host.log(2, "later is over"),
    }
}

fn watch(host: Host) {
    host.wait_until_cancelled(i32::MAX);
    let last = json!({ "action": "last", "entityType": "alert" });
    if host.call("audit.write", last).is_ok() {
        host.log(2, "stopped watching");
    }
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
