use crate::Call;
use crate::host::{Answer, Host, Reply, last_error, read, text};
use crate::sys::*;
use serde_json::{Value, json};
use std::ptr;
use std::sync::Mutex;
use std::sync::mpsc::channel;

static EARLIER: Mutex<Option<Host>> = Mutex::new(None);

pub fn check(rule: &str, call: &Call) -> Value {
    match rule {
        "sdk-version" => json!(read(unsafe { reeve_sdk_version() })),
        "keep-host" => {
            *EARLIER.lock().unwrap() = Some(call.host);
            Value::Null
        }
        "use-kept-host" => {
            let kept = EARLIER.lock().unwrap().expect("a kept host");
            json!({ "call": failed(kept.0, "device.removed", "{\"sourceId\":\"x\"}"), "cancelled": unsafe { reeve_cancelled(kept.0, 0) } })
        }
        "answer-twice" => {
            Reply(call.reply).send(Ok(json!({ "status": 201, "headers": {} })));
            Value::Null
        }
        "unknown-operation" => failed(call.host.0, "no.such", "{}"),
        "not-json" => failed(call.host.0, "device.removed", "{"),
        "missing-member" => failed(call.host.0, "device.removed", "{}"),
        "not-utf8" => {
            json!({ "status": unsafe { reeve_call(call.host.0, c"\xff".as_ptr(), ptr::null(), ptr::null_mut()) }, "error": code() })
        }
        "null-operation" => {
            json!({ "status": unsafe { reeve_call(call.host.0, ptr::null(), ptr::null(), ptr::null_mut()) }, "error": code() })
        }
        "null-host" => failed(ptr::null_mut(), "device.removed", "{}"),
        "ignored-response" => json!(unsafe {
            reeve_call(
                call.host.0,
                c"device.removed".as_ptr(),
                c"{\"sourceId\":\"x\"}".as_ptr(),
                ptr::null_mut(),
            )
        }),
        "large-request" => failed(
            call.host.0,
            "device.removed",
            &json!({ "sourceId": "x".repeat(2 << 20) }).to_string(),
        ),
        "large-log" => {
            call.host.log(2, &"xü".repeat(20 << 20));
            Value::Null
        }
        "abort" => std::process::abort(),
        "async" => both(call.host, "device.removed", json!({ "sourceId": "x" })),
        "async-failure" => both(call.host, "device.removed", json!({})),
        other => json!(format!("no rule {other}")),
    }
}

fn failed(host: *mut reeve_host, operation: &str, request: &str) -> Value {
    let mut response = ptr::null_mut();
    let status = unsafe {
        reeve_call(
            host,
            text(operation).as_ptr(),
            text(request).as_ptr(),
            &mut response,
        )
    };
    json!({ "status": status, "error": code(), "response": !response.is_null() })
}

fn code() -> String {
    last_error().code
}

fn both(host: Host, operation: &str, request: Value) -> Value {
    let (sender, receiver) = channel::<Answer>();
    host.call_async(operation, request, move |answer| {
        sender.send(answer).unwrap()
    });
    match receiver.recv().unwrap() {
        Ok(answer) => json!({ "answer": answer }),
        Err(failure) => json!({ "error": failure.code }),
    }
}
