use super::Group;
use crate::Call;
use crate::host::{Answer, Failure, Host, fail};
use serde_json::{Value, json};

const UPLOAD_BYTES: usize = 600_000;
const CHUNK_BYTES: usize = 262_144;

pub const GROUP: Group = Group {
    operations: &[],
    facts: "{}",
    call,
};

fn call(call: &Call) -> Answer {
    fail("OPERATION_UNKNOWN", call.operation)
}

pub fn play(case: &str, host: Host) -> Result<String, Failure> {
    match case {
        "read" => read_all(host),
        "read-first" => read_first(host),
        "write" => write_all(host),
        "write-refused" => Ok(why_not_written(host)),
        "write-given-up" => give_up_writing(host),
        "list" => list_all(host),
        "list-first" => list_first(host),
        other => fail("NOT_SUPPORTED", other),
    }
}

fn read_all(host: Host) -> Result<String, Failure> {
    let mut chunk = host.call("storage.read.open", json!({ "key": "log" }))?;
    if chunk["found"] == false {
        return Ok("nothing".into());
    }
    let handle = json!({ "handleId": chunk["handleId"] });
    let mut all = text(&chunk["data"]);
    while chunk["end"] == false {
        chunk = host.call("storage.read.next", handle.clone())?;
        all += &text(&chunk["data"]);
    }
    Ok(all)
}

fn read_first(host: Host) -> Result<String, Failure> {
    let chunk = host.call("storage.read.open", json!({ "key": "log" }))?;
    close(host, &chunk["handleId"])?;
    Ok(text(&chunk["data"]))
}

fn why_not_written(host: Host) -> String {
    let refusal = open_write(host).expect_err("a refusal");
    let details = refusal.details.unwrap_or_default();
    format!("{}: {} {details}", refusal.code, refusal.message)
}

fn write_all(host: Host) -> Result<String, Failure> {
    let handle = open_write(host)?;
    let mut left = UPLOAD_BYTES;
    while left > 0 {
        let size = left.min(CHUNK_BYTES);
        write(host, &handle, size)?;
        left -= size;
    }
    host.call("storage.write.commit", json!({ "handleId": handle }))?;
    Ok("written".into())
}

fn give_up_writing(host: Host) -> Result<String, Failure> {
    let handle = open_write(host)?;
    write(host, &handle, CHUNK_BYTES)?;
    close(host, &handle)?;
    Ok("given up".into())
}

fn list_all(host: Host) -> Result<String, Failure> {
    let mut page = host.call("storage.list.open", json!({ "keyPrefix": "logs/" }))?;
    let mut keys = keys_of(&page);
    while page["end"] == false {
        page = host.call("storage.list.next", json!({ "handleId": page["handleId"] }))?;
        keys.extend(keys_of(&page));
    }
    Ok(keys.join(" "))
}

fn list_first(host: Host) -> Result<String, Failure> {
    let page = host.call("storage.list.open", json!({ "keyPrefix": "logs/" }))?;
    close(host, &page["handleId"])?;
    Ok(keys_of(&page).swap_remove(0))
}

fn open_write(host: Host) -> Answer {
    let request = json!({ "key": "log", "sizeHint": UPLOAD_BYTES, "sensitive": true });
    Ok(host.call("storage.write.open", request)?["handleId"].take())
}

fn write(host: Host, handle: &Value, size: usize) -> Answer {
    host.call(
        "storage.write.chunk",
        json!({ "handleId": handle, "data": zeros(size) }),
    )
}

fn close(host: Host, handle: &Value) -> Answer {
    host.call("storage.close", json!({ "handleId": handle }))
}

fn keys_of(page: &Value) -> Vec<String> {
    page["keys"]
        .as_array()
        .expect("keys")
        .iter()
        .map(text)
        .collect()
}

fn text(value: &Value) -> String {
    value.as_str().expect("a text").into()
}

fn zeros(size: usize) -> String {
    let whole = "AAAA".repeat(size / 3);
    whole + ["", "AA==", "AAA="][size % 3]
}
