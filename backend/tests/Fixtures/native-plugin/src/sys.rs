#![allow(non_camel_case_types)]

use std::ffi::{c_char, c_int, c_void};

pub const REEVE_OK: i32 = 0;
pub const REEVE_FAILED: i32 = -4;

pub enum reeve_host {}
pub enum reeve_reply {}

pub type reeve_done = unsafe extern "C" fn(*mut c_void, i32, *const c_char, *const c_char);

#[repr(C)]
pub struct reeve_plugin {
    pub struct_size: u32,
    pub plugin_type_id: *const c_char,
    pub operations: *const *const c_char,
    pub facts_json: *const c_char,
    pub user: *mut c_void,
    pub create:
        unsafe extern "C" fn(*mut c_void, *mut reeve_host, *const c_char, *mut *mut c_void) -> i32,
    pub start: unsafe extern "C" fn(*mut c_void, *mut reeve_reply),
    pub stop: unsafe extern "C" fn(*mut c_void, *mut reeve_reply),
    pub destroy: unsafe extern "C" fn(*mut c_void),
    pub call: unsafe extern "C" fn(
        *mut c_void,
        *mut c_void,
        *mut reeve_host,
        *const c_char,
        *const c_char,
        *mut reeve_reply,
    ),
}

unsafe extern "C" {
    pub fn reeve_run(plugin: *const reeve_plugin, argc: c_int, argv: *mut *mut c_char) -> i32;
    pub fn reeve_call(
        host: *mut reeve_host,
        operation: *const c_char,
        request: *const c_char,
        response: *mut *mut c_char,
    ) -> i32;
    pub fn reeve_call_async(
        host: *mut reeve_host,
        operation: *const c_char,
        request: *const c_char,
        done: reeve_done,
        state: *mut c_void,
    ) -> i32;
    pub fn reeve_reply_ok(reply: *mut reeve_reply, response: *const c_char);
    pub fn reeve_reply_fail(
        reply: *mut reeve_reply,
        code: *const c_char,
        message: *const c_char,
        details: *const c_char,
    );
    pub fn reeve_cancelled(host: *mut reeve_host, wait_ms: i32) -> i32;
    pub fn reeve_log(host: *mut reeve_host, level: i32, message: *const c_char);
    pub fn reeve_free(text: *mut c_char);
    pub fn reeve_last_error(error: *mut *mut c_char) -> i32;
    pub fn reeve_sdk_version() -> *const c_char;
}
