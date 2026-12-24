use super::Group;
use crate::host::{Answer, Host, fail};
use crate::{Call, Instance};
use serde_json::{Value, json};
use std::sync::Mutex;

const LAMP: &str = "lamp-1";

static HEALTH: Mutex<Option<Value>> = Mutex::new(None);

pub const GROUP: Group = Group {
    operations: &["health.get", "input.command", "input.command_raw", "input.resync"],
    facts: "{}",
    call,
};

pub fn start(instance: &Instance) -> Answer {
    if instance.config["start"] == "fail" {
        return fail("INVALID_OPERATION", "The bridge does not answer.");
    }
    instance.host.log(
        2,
        &format!(
            "Started with {}",
            instance.config["name"].as_str().unwrap_or("no name")
        ),
    );
    discover(instance.host)
}

pub fn destroy(instance: &Instance) {
    if instance.config["destroy"] == "log" {
        instance.host.log(2, "Destroyed");
    }
}

pub fn stop(instance: &Instance) -> Answer {
    if instance.config["stop"] == "log" {
        let stopping = instance.host.wait_until_cancelled(0);
        instance.host.log(2, &format!("Stopping: {stopping}"));
    }
    instance.host.call(
        "device.availability",
        json!({ "sourceId": LAMP, "online": false }),
    )
}

fn call(call: &Call) -> Answer {
    match call.operation {
        "health.get" => Ok(HEALTH.lock().unwrap().clone().unwrap_or(json!({ "status": "Healthy" }))),
        "input.command" => command(call),
        "input.command_raw" => command_raw(call),
        _ => discover(call.host),
    }
}

fn command(call: &Call) -> Answer {
    let source = call.text("sourceId");
    let value = &call.request["command"]["values"][0];
    let Some(on) = value["boolValue"].as_bool() else {
        return fail(
            "NOT_SUPPORTED",
            format!(
                "The lamp cannot set {}.",
                value["key"].as_str().unwrap_or_default()
            ),
        );
    };
    let state = json!({ "type": "Light", "sourceId": source, "friendlyName": "Lamp", "online": true, "isOn": on });
    call.host.call("device.state", json!({ "sourceId": source, "state": state, "reportedKeys": ["isOn"], "rawPayload": "{\"on\":1}" }))
}

fn command_raw(call: &Call) -> Answer {
    let source = call.text("sourceId");
    match call.text("commandName") {
        "raw_state" => call.host.call("device.state", json!({ "sourceId": source, "rawPayload": call.text("payloadJson") })),
        "remove" => call.host.call("device.removed", json!({ "sourceId": source })),
        "press" => call.host.call(
            "device.event",
            json!({ "sourceId": source, "event": { "eventType": "button", "payload": { "buttonIndex": 1 }, "occurredAtUtc": "1970-01-01T00:00:00+00:00" } }),
        ),
        "degrade" => {
            let health = json!({ "status": "Degraded", "message": call.text("payloadJson"), "checkedAtUtc": "1970-01-01T00:00:00+00:00" });
            if super::is_left_out("health.get") {
                call.host.call("health.report", health)
            } else {
                *HEALTH.lock().unwrap() = Some(health);
                Ok(Value::Null)
            }
        }
        "argument" => fail("INVALID_ARGUMENT", "The payload is wrong."),
        "timeout" => fail("TIMEOUT", "The lamp does not answer."),
        "wait" => {
            while !call.host.wait_until_cancelled(1000) {}
            call.instance().host.call("device.availability", json!({ "sourceId": source, "online": false }))
        }
        other => fail("NOT_SUPPORTED", format!("The lamp does not know {other}.")),
    }
}

fn discover(host: Host) -> Answer {
    let power = json!({ "stateKey": "isOn", "displayName": "Power", "isControllable": true });
    host.call("device.discovered", json!({ "device": { "deviceKind": "light", "sourceId": LAMP, "friendlyName": "Lamp", "state": power } }))?;
    host.call(
        "device.availability",
        json!({ "sourceId": LAMP, "online": true }),
    )?;
    Ok(Value::Null)
}
