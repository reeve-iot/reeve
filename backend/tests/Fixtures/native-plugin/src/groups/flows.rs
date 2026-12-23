use super::Group;
use crate::host::{Answer, fail};
use crate::{Call, rules};
use serde_json::{Value, json};

pub const GROUP: Group = Group {
    operations: &[
        "config_flow.start",
        "config_flow.submit",
        "config_flow.ended",
        "repair_flow.start",
        "repair_flow.submit",
        "action_flow.start",
        "action_flow.submit",
        "action_flow.ended",
        "oauth.refresh_context",
    ],
    facts: r#"{ "repairFlowIds": ["reconnect", "broken"] }"#,
    call,
};

fn call(call: &Call) -> Answer {
    match call.operation {
        "config_flow.start" => step("form"),
        "repair_flow.start" => repair(call.text("repairFlowId")),
        "oauth.refresh_context" => refresh_context(call),
        "action_flow.start" => Ok(
            json!({ "id": "intro", "title": format!("Action {}", call.text("actionId")), "mode": "InfoMessage" }),
        ),
        "config_flow.ended" | "action_flow.ended" => ended(call),
        _ => submit(call),
    }
}

fn repair(id: &str) -> Answer {
    if id == "broken" {
        return fail("INVALID_OPERATION", "The repair cannot start.");
    }
    Ok(
        json!({ "id": "intro", "title": format!("Repair {id}"), "description": "Press next.", "mode": "InfoMessage" }),
    )
}

fn refresh_context(call: &Call) -> Answer {
    match call.instance().config["oauth"].as_str() {
        Some("fail") => fail("INVALID_OPERATION", "The client is unknown."),
        Some(client) => Ok(json!({ "context": {
            "tokenEndpoint": "https://auth.example/token",
            "clientId": client,
            "clientSecret": "secret",
        } })),
        None => Ok(json!({})),
    }
}

fn ended(call: &Call) -> Answer {
    let flow = call.text("flowId");
    if flow.starts_with("notify.") {
        let request = json!({ "instanceId": "11111111-1111-1111-1111-111111111111", "title": "Title", "message": "Text", "level": "Info" });
        return call.host.call(flow, request);
    }
    let text = format!("Ended {flow}: {}", call.text("reason"));
    if flow == "fail" {
        return fail("INVALID_OPERATION", text);
    }
    Ok(Value::Null)
}

fn step(name: &str) -> Answer {
    Ok(match name {
        "form" => json!({
            "id": "form", "title": "Fill in", "description": "All of them", "mode": "Form", "allowBack": true,
            "fields": [
                { "name": "host", "label": "Host", "type": "Text", "required": true, "sensitive": false, "defaultValue": "192.0.2.1", "description": "The address" },
                { "name": "key", "label": "Key", "type": "Password", "required": false, "sensitive": true },
                { "name": "mode", "label": "Mode", "type": "Select", "required": false, "sensitive": false, "defaultValue": "a",
                  "options": [{ "value": "a", "label": "First" }, { "value": "b", "label": "Second" }] },
            ],
        }),
        "info" => {
            json!({ "id": "info", "title": "Read this", "description": "Grüße, 日本 <b>", "mode": "InfoMessage" })
        }
        "polling" => {
            json!({ "id": "polling", "title": "Wait", "mode": "Polling", "pollIntervalMs": 1500 })
        }
        "validate" => json!({ "id": "validate", "title": "Check", "mode": "Validate" }),
        "client" => {
            json!({ "id": "client", "title": "Scan", "mode": "ClientValue", "clientValueKind": "qr-code", "clientValueHints": { "formats": "qr" } })
        }
        "oauth" => sign_in(json!({
            "authorizationEndpoint": "https://auth.example/authorize",
            "tokenEndpoint": "https://auth.example/token?x=1",
            "clientId": "client",
            "clientSecret": "secret",
            "scopes": ["read", "write"],
            "pkce": false,
            "additionalAuthParams": { "prompt": "consent" },
        })),
        "oauth-relative" => sign_in(json!({
            "authorizationEndpoint": "/authorize",
            "tokenEndpoint": "https://auth.example/token",
            "clientId": "client",
            "clientSecret": "secret",
            "scopes": [],
        })),
        _ => return fail("INVALID_ARGUMENT", format!("There is no step '{name}'.")),
    })
}

fn sign_in(definition: Value) -> Value {
    json!({ "id": "oauth", "title": "Sign in", "mode": "OAuth2", "oAuth2Definition": definition })
}

fn report(call: &Call, request: Value) -> Answer {
    call.host.call(call.text("stepId"), request)?;
    Ok(json!({ "kind": "Retry", "message": "Reported" }))
}

fn submit(call: &Call) -> Answer {
    match call.text("stepId") {
        "echo" => Ok(json!({ "kind": "Finish", "finalConfig": { "seen": call.request } })),
        "values" => Ok(
            json!({ "kind": "Finish", "finalConfig": { "text": "a", "number": 1.5, "yes": true, "none": null, "list": [1, "b"], "object": { "x": null } } }),
        ),
        "empty" => Ok(json!({ "kind": "Finish", "finalConfig": {} })),
        "next" => {
            let name = call.request["answers"]["step"].as_str().unwrap_or_default();
            Ok(json!({ "kind": "Next", "step": step(name)? }))
        }
        "retry" => Ok(json!({ "kind": "Retry", "message": "Try again" })),
        "error" => Ok(json!({ "kind": "Error", "message": "Not possible" })),
        "poll" => Ok(json!({ "kind": "Poll", "stepId": "polling", "intervalMs": 250 })),
        "log" => {
            call.host.log(2, "In a step");
            Ok(json!({ "kind": "Retry", "message": "Logged" }))
        }
        "report" => {
            call.host.call(
                "device.availability",
                json!({ "sourceId": "lamp-1", "online": false }),
            )?;
            Ok(json!({ "kind": "Retry", "message": "Reported" }))
        }
        "device.discovered" => report(
            call,
            json!({ "device": { "deviceKind": "light", "sourceId": "lamp-2", "friendlyName": "Lamp", "state": { "stateKey": "isOn", "displayName": "Power", "isControllable": true } } }),
        ),
        "device.removed" => report(call, json!({ "sourceId": "lamp-1" })),
        "device.state" => report(
            call,
            json!({
                "sourceId": "lamp-1",
                "state": { "type": "Light", "sourceId": "lamp-1", "friendlyName": "Lamp", "online": true, "isOn": true },
                "reportedKeys": ["isOn"],
                "rawPayload": "{\"on\":1}",
            }),
        ),
        "device.capabilities" => report(
            call,
            json!({ "sourceId": "lamp-1", "descriptor": { "deviceType": "Light", "capabilities": [] } }),
        ),
        "device.availability" => report(call, json!({ "sourceId": "lamp-1", "online": true })),
        "device.event" => report(
            call,
            json!({ "sourceId": "lamp-1", "event": { "eventType": "button", "payload": { "buttonIndex": 1 }, "occurredAtUtc": "1970-01-01T00:00:00+00:00" } }),
        ),
        "rights" => {
            let info = call.host.call("host.info", json!({}))?;
            Ok(json!({ "kind": "Retry", "message": info["grantedPermissions"].to_string() }))
        }
        "wait" => {
            while !call.host.wait_until_cancelled(1000) {}
            fail("CANCELLED", "The step was given up.")
        }
        "nothing" => Ok(Value::Null),
        "unknown-kind" => Ok(json!({ "kind": "Later" })),
        "next-without-step" => Ok(json!({ "kind": "Next" })),
        "whose" => Ok(
            json!({ "kind": "Retry", "message": if call.instance.is_some() { "instance" } else { "type" } }),
        ),
        "argument" => fail("INVALID_ARGUMENT", "A bad argument"),
        "unsupported" => fail("NOT_SUPPORTED", "Not supported here"),
        "keep-host" | "use-kept-host" => {
            let seen = rules::check(call.text("stepId"), call).to_string();
            Ok(json!({ "kind": "Retry", "message": seen }))
        }
        other => fail("INVALID_OPERATION", format!("There is no step {other}.")),
    }
}
