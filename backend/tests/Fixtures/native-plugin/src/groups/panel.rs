use super::Group;
use crate::Call;
use crate::host::{Answer, fail};
use serde_json::{Value, json};

pub const GROUP: Group = Group {
    operations: &[
        "menu.get",
        "view.build",
        "diagnostics.collect",
        "diagnostics.view",
        "notification.send",
        "notification.test",
        "discovery.scan",
        "onboarding.context",
        "onboarding.complete",
        "input.describe_removal",
        "input.sources_removed",
        "input.redescribe",
    ],
    facts: r#"{ "discoveryProviderType": "suite-lan", "onboardingKind": "suite-kind", "onboardingDisplayName": "Suite onboarding" }"#,
    call,
};

fn call(call: &Call) -> Answer {
    match call.operation {
        "menu.get" => menu(call),
        "view.build" => view(call),
        "diagnostics.collect" => match configured(call, "diagnostics") {
            "fail" => failed("diagnostics"),
            _ => Ok(json!({ "values": {
                "text": "Grüße", "count": 3, "ratio": 0.25, "on": true, "nothing": null, "list": [1, "two", null], "nested": { "inner": false },
            } })),
        },
        "diagnostics.view" => match configured(call, "diagnostics") {
            "fail" => failed("diagnostics"),
            "none" => Ok(json!({})),
            _ => Ok(
                json!({ "view": { "componentKind": "suite-diagnostics", "payload": "{\"ok\":true}" } }),
            ),
        },
        "notification.send" | "notification.test" => notify(call),
        "discovery.scan" => discover(call),
        "onboarding.context" => match configured(call, "thread") {
            "fail" => failed("thread"),
            "none" => Ok(json!({})),
            "anonymous" => Ok(json!({ "thread": { "operationalDatasetTlv": "0e08" } })),
            _ => Ok(
                json!({ "thread": { "operationalDatasetTlv": "0e08", "borderAgentId": "border-1" } }),
            ),
        },
        "onboarding.complete" => complete(call),
        "input.describe_removal" => match call.text("sourceId") {
            "plain" => Ok(json!({})),
            "fail" => failed("describe"),
            source => Ok(json!({ "text": format!("Removing {source} forgets its key.") })),
        },
        "input.sources_removed" => removed(call),
        _ => redescribe(call),
    }
}

fn menu(call: &Call) -> Answer {
    match configured(call, "menu") {
        "fail" => failed("menu"),
        "empty" => Ok(json!({})),
        "unnamed" => Ok(json!({ "views": [{ "viewId": "status", "label": null }] })),
        "own-failure" => fail("LAMP_BROKEN", "The lamp is broken."),
        _ => Ok(json!({
            "views": [{ "viewId": "status", "label": "Status" }, { "viewId": "log", "label": "Protokoll – 日誌" }],
            "navigation": [{ "label": "Status", "viewId": "status", "icon": "gauge" }, { "label": "Log", "viewId": "log" }],
            "actions": [
                { "actionId": "pair", "label": "Action pair" },
                { "actionId": "scan", "label": "Action scan", "requiredClientCapability": "camera" },
            ],
        })),
    }
}

fn view(call: &Call) -> Answer {
    match call.text("viewId") {
        "status" => Ok(
            json!({ "content": { "componentKind": "suite-status", "payload": "{\"view\":\"status\",\"text\":\"Grüße <b>\"}" } }),
        ),
        "none" => Ok(json!({})),
        other => failed(other),
    }
}

fn notify(call: &Call) -> Answer {
    let title = call.text("title");
    if title.starts_with("fail") {
        return failed(title);
    }
    let request = &call.request;
    let written = format!(
        "{title}|{}|{}|{}",
        word(&request["message"]),
        word(&request["level"]),
        word(&request["userId"])
    );
    if call.operation == "notification.test" {
        return Ok(json!({ "channels": [
            { "channelName": "good", "success": true },
            { "channelName": "bad", "success": false, "errorMessage": written },
        ] }));
    }
    call.host.log(2, &format!("Notified {written}"));
    Ok(Value::Null)
}

fn discover(call: &Call) -> Answer {
    match configured(call, "discovery") {
        "fail" => failed("discovery"),
        "none" => Ok(json!({ "candidates": [] })),
        _ => Ok(json!({ "candidates": [
            {
                "type": "suite-lan",
                "identifier": "192.0.2.10:80",
                "suggestedPluginTypeId": "suite",
                "metadata": { "model": "A1", "channels": 2, "secure": false, "serial": null },
            },
            { "type": "suite-lan", "identifier": "192.0.2.11:80", "metadata": {} },
        ] })),
    }
}

fn complete(call: &Call) -> Answer {
    let (result, thread) = (&call.request["result"], &call.request["context"]["thread"]);
    let (location, device) = (&result["networkLocation"], &result["deviceDescriptor"]);
    match word(&result["passcode"]) {
        "failed" => Ok(json!({ "nodeId": "", "fabricId": "", "status": "Failed" })),
        "interview" => {
            Ok(json!({ "nodeId": "n", "fabricId": "f", "status": "NodeJoinedInterviewIncomplete" }))
        }
        "throw" => failed("complete"),
        passcode => Ok(json!({
            "nodeId": format!(
                "{}:{}|{passcode}|{}-{}-{}",
                word(&location["ipAddress"]), location["port"], device["vendorId"], device["productId"], device["deviceType"]
            ),
            "fabricId": format!("{}|{}", word(&thread["operationalDatasetTlv"]), word(&thread["borderAgentId"])),
            "status": "Commissioned",
        })),
    }
}

fn removed(call: &Call) -> Answer {
    let request = &call.request;
    let sources = list(&request["removedSourceIds"]);
    if sources == "fail" {
        return failed("removed");
    }
    let left = list(&request["remainingSourceIds"]);
    call.host.log(
        2,
        &format!(
            "Removed {sources}, left {left}, by {}",
            word(&request["actorUserId"])
        ),
    );
    Ok(Value::Null)
}

fn redescribe(call: &Call) -> Answer {
    let options = &call.request["options"];
    match call.text("sourceId") {
        "gone" => Ok(
            json!({ "kind": "Unreachable", "reason": format!("interview {}, history {}", options["interview"], options["includeHistory"]) }),
        ),
        "foreign" => Ok(json!({ "kind": "NotOwner" })),
        "fixed" => Ok(json!({ "kind": "NotSupported" })),
        "fixed-why" => Ok(json!({ "kind": "NotSupported", "reason": "Too old" })),
        "fail" => failed("redescribe"),
        "bare" => Ok(json!({ "kind": "Described" })),
        source => {
            let power =
                json!({ "stateKey": "isOn", "displayName": "Power", "isControllable": true });
            Ok(json!({
                "kind": "Described",
                "devices": [{ "deviceKind": "light", "sourceId": source, "friendlyName": "Lamp", "state": power }],
                "replacesSourceIds": ["old"],
                "replacements": [{ "oldSourceId": "old", "oldChannelSourceId": "old/1", "newSourceId": source, "newChannelNumber": 2, "oldChannelNumber": 1 }],
            }))
        }
    }
}

fn failed(what: &str) -> Answer {
    match what {
        "fail-argument" => fail("INVALID_ARGUMENT", "A bad argument."),
        "fail-unsupported" => fail("NOT_SUPPORTED", "Not supported here."),
        _ => fail("INVALID_OPERATION", format!("Failed on purpose: {what}.")),
    }
}

fn configured<'a>(call: &'a Call, name: &str) -> &'a str {
    call.instance().config[name].as_str().unwrap_or_default()
}

fn word(value: &Value) -> &str {
    value.as_str().unwrap_or("-")
}

fn list(value: &Value) -> String {
    value
        .as_array()
        .into_iter()
        .flatten()
        .map(word)
        .collect::<Vec<_>>()
        .join(",")
}
