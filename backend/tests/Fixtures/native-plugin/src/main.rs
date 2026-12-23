mod groups;
mod host;
mod rules;
mod sys;

use host::{Answer, Host, Reply, fail, read, text};
use serde_json::{Value, json};
use std::ffi::{c_char, c_void};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr;
use sys::*;

pub struct Instance {
    pub host: Host,
    pub config: Value,
}

pub struct Call<'a> {
    pub instance: Option<&'a Instance>,
    pub host: Host,
    pub operation: &'a str,
    pub request: Value,
    pub reply: *mut reeve_reply,
}

impl Call<'_> {
    pub fn instance(&self) -> &Instance {
        self.instance.expect("an operation of an instance")
    }

    pub fn text(&self, name: &str) -> &str {
        self.request[name].as_str().unwrap_or_default()
    }
}

unsafe extern "C" fn create(
    _: *mut c_void,
    host: *mut reeve_host,
    config: *const c_char,
    instance: *mut *mut c_void,
) -> i32 {
    let config: Value = serde_json::from_str(&read(config)).expect("the configuration");
    if config["create"] == "fail" {
        return REEVE_FAILED;
    }
    let made = Box::new(Instance {
        host: Host(host),
        config,
    });
    unsafe { *instance = Box::into_raw(made) as *mut c_void };
    REEVE_OK
}

unsafe extern "C" fn start(instance: *mut c_void, reply: *mut reeve_reply) {
    answer(reply, || {
        groups::core::start(unsafe { &*(instance as *const Instance) })
    });
}

unsafe extern "C" fn stop(instance: *mut c_void, reply: *mut reeve_reply) {
    answer(reply, || {
        groups::core::stop(unsafe { &*(instance as *const Instance) })
    });
}

unsafe extern "C" fn destroy(instance: *mut c_void) {
    drop(unsafe { Box::from_raw(instance as *mut Instance) });
}

unsafe extern "C" fn call(
    _: *mut c_void,
    instance: *mut c_void,
    host: *mut reeve_host,
    operation: *const c_char,
    request: *const c_char,
    reply: *mut reeve_reply,
) {
    answer(reply, || {
        let operation = read(operation);
        let request = serde_json::from_str(&read(request)).expect("the request");
        let instance = unsafe { (instance as *const Instance).as_ref() };
        groups::call(&Call {
            instance,
            host: Host(host),
            operation: &operation,
            request,
            reply,
        })
    });
}

fn answer(reply: *mut reeve_reply, work: impl FnOnce() -> Answer) {
    let answer = catch_unwind(AssertUnwindSafe(work))
        .unwrap_or_else(|_| fail("PANIC", "The plugin panicked."));
    Reply(reply).send(answer);
}

fn main() {
    let omitted = std::env::var("SUITE_OMITTED_OPERATIONS").unwrap_or_default();
    let operations: Vec<_> = groups::operations()
        .into_iter()
        .filter(|name| !omitted.split(',').any(|other| other == *name))
        .map(text)
        .collect();
    let mut names: Vec<_> = operations.iter().map(|name| name.as_ptr()).collect();
    names.push(ptr::null());
    let type_id = text("suite");
    let facts = text(json!(groups::facts()).to_string());
    let plugin = reeve_plugin {
        struct_size: size_of::<reeve_plugin>() as u32,
        plugin_type_id: type_id.as_ptr(),
        operations: names.as_ptr(),
        facts_json: facts.as_ptr(),
        user: ptr::null_mut(),
        create,
        start,
        stop,
        destroy,
        call,
    };
    std::process::exit(
        if unsafe { reeve_run(&plugin, 0, ptr::null_mut()) } == REEVE_OK {
            0
        } else {
            1
        },
    );
}
