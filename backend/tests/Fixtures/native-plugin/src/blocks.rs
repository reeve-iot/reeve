use std::collections::BTreeMap;
use std::sync::mpsc::{Receiver, Sender, channel};
use std::sync::{Barrier, LazyLock, Mutex, OnceLock};
use std::thread;

use serde::Deserialize;
use serde_json::value::RawValue;
use serde_json::{Value, json};

use crate::reeve::{Failure, Host, LOG_INFO, Reply};

const TYPED: &str = r#"{"outputs":{"text":"grün \"1\"\n","count":7,"ratio":2.5,"whole":100,"flag":true,"nothing":null,
    "at":"2026-01-02T03:04:05+02:00","id":"0b1f2a3c-1111-2222-3333-444455556666","list":[1,null,"a"],"map":{"Deep":[true]}}}"#;

static BARRIER: OnceLock<Barrier> = OnceLock::new();

static AFTER_REPLY: LazyLock<(Sender<String>, Mutex<Receiver<String>>)> = LazyLock::new(|| {
    let (sender, receiver) = channel();
    (sender, Mutex::new(receiver))
});

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Run {
    block_type_id: String,
    inputs: BTreeMap<String, Box<RawValue>>,
    execution_id: String,
    user_id: String,
    declared_outputs: Vec<String>,
    host_time: String,
    node_id: Option<String>,
}

impl Run {
    fn value(&self, name: &str) -> Value {
        self.inputs
            .get(name)
            .map_or(Value::Null, |raw| serde_json::from_str(raw.get()).unwrap())
    }

    fn text(&self, name: &str) -> String {
        self.value(name).as_str().unwrap_or_default().to_owned()
    }

    fn flag(&self, name: &str) -> bool {
        self.value(name) == json!(true)
    }
}

pub fn execute(host: Host, request: &str, reply: Reply) {
    let run: Run = serde_json::from_str(request).unwrap();
    match run.block_type_id.as_str() {
        "block.echo" => reply.ok(format!(
            r#"{{"outputs":{}}}"#,
            serde_json::to_string(&run.inputs).unwrap()
        )),
        "block.run" => describe(host, &run, reply),
        "block.outputs" => outputs(&run, reply),
        "block.fail" => fail(&run, reply),
        "block.secret" => secret(host, &run, reply),
        "block.wait" => wait(host, reply),
        "block.meet" => meet(host, &run, reply),
        "block.secret_after_reply" => secret_after_reply(host, reply),
        "block.what_came_after_reply" => answer(
            reply,
            json!({ "error": AFTER_REPLY.1.lock().unwrap().recv().unwrap() }),
        ),
        other => reply.fail("NOT_SUPPORTED", other, None),
    }
}

fn answer(reply: Reply, outputs: Value) {
    reply.ok(json!({ "outputs": outputs }).to_string());
}

fn describe(host: Host, run: &Run, reply: Reply) {
    let info: Value = serde_json::from_str(&host.call("host.info", "{}").unwrap()).unwrap();
    answer(
        reply,
        json!({
            "nodeId": run.node_id,
            "executionId": run.execution_id,
            "userId": run.user_id,
            "declaredOutputs": run.declared_outputs,
            "permissions": info["grantedPermissions"],
            "year": run.host_time[..4].parse::<i32>().unwrap(),
        }),
    );
}

fn outputs(run: &Run, reply: Reply) {
    match run.text("mode").as_str() {
        "typed" => reply.ok(TYPED),
        "none" => reply.nothing(),
        "uncarried" => reply.fail(
            "FAILED",
            "The output 'bad' holds a value of type System.Action that cannot be carried as JSON.",
            Some(&json!({ "output": "bad", "exceptionType": "Action" }).to_string()),
        ),
        "null" => reply.ok("null"),
        "list" => reply.ok("[1]"),
        "empty" => reply.ok("{}"),
        "text" => reply.ok("no json"),
        "bytes" => reply.ok(b"{\"outputs\":{\"a\":\"\xff\"}}"),
        mode => panic!("There is no mode {mode}."),
    }
}

fn fail(run: &Run, reply: Reply) {
    let message = run.text("message");
    match run.text("kind").as_str() {
        "Panic" => panic!("{message}"),
        "Plain" => reply.fail(&run.text("code"), &message, None),
        "Unreadable" => reply.fail("FAILED", &message, Some(r#"{"kind":"Strange"}"#)),
        kind => {
            let details = json!({ "kind": kind, "workflowCode": run.value("code"), "exceptionType": run.value("type") });
            reply.fail("FAILED", &message, Some(&details.to_string()));
        }
    }
}

fn reveal(host: Host, run: &Run) -> Result<Value, Failure> {
    let request = json!({ "input": run.text("input"), "value": run.value("headers") });
    let answer: Value =
        serde_json::from_str(&host.call("block.secret", &request.to_string())?).unwrap();
    Ok(answer["values"].clone())
}

fn secret(host: Host, run: &Run, reply: Reply) {
    let times = if run.flag("twice") { 2 } else { 1 };
    let revealed: Result<Vec<Value>, Failure> = thread::scope(|scope| {
        let calls: Vec<_> = (0..times)
            .map(|_| scope.spawn(|| reveal(host, run)))
            .collect();
        calls.into_iter().map(|call| call.join().unwrap()).collect()
    });
    match revealed {
        Ok(values) => answer(reply, json!({ "values": values })),
        Err(failure) if run.flag("raise") => reply.fail(
            &failure.code,
            &failure.message,
            failure
                .details
                .map(|details| details.to_string())
                .as_deref(),
        ),
        Err(failure) => {
            let given_up = if failure.code == "CANCELLED" {
                "True"
            } else {
                "False"
            };
            host.log(
                LOG_INFO,
                &format!("The secret was refused, the run was given up: {given_up}"),
            );
            let details = failure.details.unwrap_or_default();
            answer(
                reply,
                json!({
                    "type": details["exceptionType"],
                    "message": failure.message,
                    "workflowCode": details["workflowCode"],
                }),
            );
        }
    }
}

fn secret_after_reply(host: Host, reply: Reply) {
    answer(reply, json!({}));
    let failure = host
        .call("block.secret", r#"{"input":"headers","value":{}}"#)
        .unwrap_err();
    AFTER_REPLY.0.send(failure.code).unwrap();
}

fn wait(host: Host, reply: Reply) {
    host.log(LOG_INFO, "waiting");
    while !host.cancelled(i32::MAX) {}
    host.log(LOG_INFO, "cancelled");
    answer(reply, json!({ "late": true }));
}

fn meet(host: Host, run: &Run, reply: Reply) {
    host.log(LOG_INFO, "arrived");
    let count = run.value("count").as_u64().unwrap() as usize;
    BARRIER.get_or_init(|| Barrier::new(count)).wait();
    answer(reply, json!({ "met": true }));
}
