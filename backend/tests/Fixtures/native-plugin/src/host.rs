use crate::sys::*;
use serde_json::Value;
use std::ffi::{CStr, CString, c_char, c_void};
use std::ptr;

pub struct Failure {
    pub code: String,
    pub message: String,
    pub details: Option<Value>,
}

pub type Answer = Result<Value, Failure>;

pub fn fail<T>(code: &str, message: impl Into<String>) -> Result<T, Failure> {
    Err(Failure {
        code: code.into(),
        message: message.into(),
        details: None,
    })
}

#[derive(Clone, Copy)]
pub struct Host(pub *mut reeve_host);

unsafe impl Send for Host {}
unsafe impl Sync for Host {}

impl Host {
    pub fn call(self, operation: &str, request: Value) -> Answer {
        let mut response = ptr::null_mut();
        let status = unsafe {
            reeve_call(
                self.0,
                text(operation).as_ptr(),
                text(request.to_string()).as_ptr(),
                &mut response,
            )
        };
        if status == REEVE_OK {
            Ok(taken(response))
        } else {
            Err(last_error())
        }
    }

    pub fn call_async(
        self,
        operation: &str,
        request: Value,
        done: impl FnOnce(Answer) + Send + 'static,
    ) {
        let state = Box::into_raw(Box::new(Box::new(done) as Box<dyn FnOnce(Answer) + Send>));
        let status = unsafe {
            reeve_call_async(
                self.0,
                text(operation).as_ptr(),
                text(request.to_string()).as_ptr(),
                finished,
                state as *mut c_void,
            )
        };
        if status != REEVE_OK {
            (unsafe { Box::from_raw(state) })(Err(last_error()));
        }
    }

    pub fn wait_until_cancelled(self, milliseconds: i32) -> bool {
        unsafe { reeve_cancelled(self.0, milliseconds) == 1 }
    }

    pub fn log(self, level: i32, message: &str) {
        unsafe { reeve_log(self.0, level, text(message).as_ptr()) }
    }
}

pub struct Reply(pub *mut reeve_reply);

impl Reply {
    pub fn send(self, answer: Answer) {
        match answer {
            Ok(Value::Null) => unsafe { reeve_reply_ok(self.0, ptr::null()) },
            Ok(value) => unsafe { reeve_reply_ok(self.0, text(value.to_string()).as_ptr()) },
            Err(failure) => {
                let details = failure.details.map(|details| text(details.to_string()));
                let details = details
                    .as_ref()
                    .map_or(ptr::null(), |details| details.as_ptr());
                unsafe {
                    reeve_reply_fail(
                        self.0,
                        text(failure.code).as_ptr(),
                        text(failure.message).as_ptr(),
                        details,
                    )
                }
            }
        }
    }
}

pub fn text(value: impl Into<Vec<u8>>) -> CString {
    CString::new(value).expect("a text without a zero byte")
}

pub fn read(value: *const c_char) -> String {
    unsafe { CStr::from_ptr(value) }
        .to_str()
        .expect("UTF-8")
        .to_owned()
}

pub fn last_error() -> Failure {
    let mut error = ptr::null_mut();
    unsafe { reeve_last_error(&mut error) };
    failure_of(&taken(error))
}

fn failure_of(error: &Value) -> Failure {
    Failure {
        code: error["code"].as_str().unwrap_or_default().into(),
        message: error["message"].as_str().unwrap_or_default().into(),
        details: error.get("details").cloned(),
    }
}

fn taken(value: *mut c_char) -> Value {
    if value.is_null() {
        return Value::Null;
    }
    let json = read(value);
    unsafe { reeve_free(value) };
    serde_json::from_str(&json).expect("JSON of the library")
}

unsafe extern "C" fn finished(
    state: *mut c_void,
    status: i32,
    response: *const c_char,
    error: *const c_char,
) {
    let done = unsafe { Box::from_raw(state as *mut Box<dyn FnOnce(Answer) + Send>) };
    let json = serde_json::from_str(&read(if status == REEVE_OK { response } else { error }))
        .expect("JSON of the library");
    done(if status == REEVE_OK {
        Ok(json)
    } else {
        Err(failure_of(&json))
    });
}
