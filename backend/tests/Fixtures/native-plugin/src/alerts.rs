use std::collections::HashMap;
use std::sync::{LazyLock, Mutex};

use serde_json::{Value, json};

use crate::reeve::{Failure, Host};

const INFORMATION: i32 = 2;
const LEVELS: std::ops::RangeInclusive<i32> = 0..=5;
const FOREVER: i32 = i32::MAX;

static FAREWELLS: LazyLock<Mutex<HashMap<String, Value>>> = LazyLock::new(Mutex::default);
static KEPT: Mutex<Option<Host>> = Mutex::new(None);

pub fn call(host: Host, operation: &str, request: &Value) -> Result<(), Failure> {
    let subscriber = text(request, "subscriber");
    match operation {
        "alert.subscribe" => subscribe(host, subscriber),
        "alert.deliver" => deliver(host, subscriber, &request["alert"]),
        "alert.unsubscribe" => unsubscribe(host, subscriber),
        _ => Err(Failure::new("NOT_SUPPORTED", operation)),
    }
}

fn subscribe(host: Host, subscriber: &str) -> Result<(), Failure> {
    match subscriber {
        "TwinFailingAlertSubscriber" => {
            host.log(INFORMATION, "failing");
            fail("operation", "the subscriber does not start")
        }
        "TwinPanickingAlertSubscriber" => {
            host.log(INFORMATION, "panicking");
            fail("panic", "the subscriber broke")
        }
        _ => audit(host, "subscribed", None),
    }
}

fn deliver(host: Host, subscriber: &str, alert: &Value) -> Result<(), Failure> {
    let message = text(alert, "message");
    match text(alert, "code") {
        "record" => audit(host, "record", Some(members(alert))),
        "steps" => steps(host),
        "log" => {
            LEVELS.for_each(|level| host.log(level, &format!("level {level}")));
            Ok(())
        }
        "ask" => audit(host, message, None).inspect_err(|failure| {
            if failure.code == "CANCELLED" {
                host.log(INFORMATION, &format!("given up: {message}"));
            }
        }),
        "wait" => wait(host, message),
        "fail" => fail(text(alert, "severity"), message),
        "farewell" => {
            FAREWELLS.lock().unwrap().insert(subscriber.to_owned(), alert.clone());
            Ok(())
        }
        "keep" => {
            *KEPT.lock().unwrap() = Some(host);
            Ok(())
        }
        "use_kept" => {
            let kept = KEPT.lock().unwrap().take().expect("no host was kept");
            let outcome = audit(kept, message, None).map_or_else(|failure| failure.code, |()| "OK".to_owned());
            audit(host, &outcome, None)
        }
        _ => Ok(()),
    }
}

fn unsubscribe(host: Host, subscriber: &str) -> Result<(), Failure> {
    host.log(INFORMATION, "unsubscribed");
    let farewell = FAREWELLS.lock().unwrap().remove(subscriber);
    match farewell {
        Some(alert) if text(&alert, "severity") == "say" => audit(host, text(&alert, "message"), None),
        Some(alert) => fail(text(&alert, "severity"), text(&alert, "message")),
        None => Ok(()),
    }
}

fn steps(host: Host) -> Result<(), Failure> {
    audit(host, "first", None)?;
    host.log(INFORMATION, "between");
    audit(host, "second", None)?;
    audit(host, "third", None)
}

fn wait(host: Host, name: &str) -> Result<(), Failure> {
    host.log(INFORMATION, &format!("waiting: {name}"));
    while host.cancelled(FOREVER) == 0 {}
    host.log(INFORMATION, &format!("cancelled: {name}"));
    Err(Failure::new("CANCELLED", "the delivery was given up"))
}

fn fail(kind: &str, message: &str) -> Result<(), Failure> {
    let code = match kind {
        "operation" => "INVALID_OPERATION",
        "argument" => "INVALID_ARGUMENT",
        "unsupported" => "NOT_SUPPORTED",
        "panic" => panic!("{message}"),
        _ => "OUT_OF_PAPER",
    };
    Err(Failure::new(code, message))
}

fn audit(host: Host, action: &str, metadata: Option<Value>) -> Result<(), Failure> {
    let request = json!({ "action": action, "entityType": "alert", "metadata": metadata });
    host.call("audit.write", &request).map(|_| ())
}

fn members(alert: &Value) -> Value {
    json!({
        "issueId": alert["issueId"],
        "pluginInstanceId": alert["pluginInstanceId"],
        "code": alert["code"],
        "severity": alert["severity"],
        "message": alert["message"],
        "fixHint": alert["fixHint"],
        "repairFlowId": alert["repairFlowId"],
        "raisedAtUtc": alert["raisedAtUtc"],
    })
}

fn text<'a>(object: &'a Value, member: &str) -> &'a str {
    object[member].as_str().unwrap_or_default()
}
