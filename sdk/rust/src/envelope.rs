//! The Reeve capability wire ABI: request block in, response **envelope** out.
//!
//! Every gated/baseline capability host function has the same raw Extism shape:
//!
//! ```text
//! <capability>(reqPtr: u64) -> respPtr: u64
//! ```
//!
//! * `reqPtr` is the Extism memory offset of a guest-allocated UTF-8 JSON
//!   request block.
//! * the return is the Extism memory offset of a **host-allocated** UTF-8 JSON
//!   *response envelope* block.
//!
//! `extism-pdk`'s `#[host_fn]` attribute macro does the alloc/call/read/free
//! memory dance for us: declaring an import as `fn name(req: String) -> String`
//! makes the macro allocate the `String` argument as a block, pass its offset,
//! then read the returned offset's bytes back into a `String`. So at this layer
//! we work purely in JSON strings; the only contract we must nail is the
//! host-function **names** and the **namespace** (`extism:host/user`), plus the
//! envelope decode.
//!
//! The response envelope is exactly one of:
//!
//! ```json
//! { "ok": true,  "value": <any-or-null> }
//! { "ok": false, "error": "<machine>", "code": "<perm-or-null>", "message": "<human>" }
//! ```

use serde::de::DeserializeOwned;
use serde::Deserialize;
use serde_json::Value;

use crate::error::HostError;

/// The Extism host-import namespace the Reeve host links capabilities under.
///
/// This is also `extism-pdk`'s default `#[host_fn]` namespace, so the `extern`
/// block below does not need to name it explicitly — but it is asserted here as
/// the single source of truth. A mismatch here silently breaks every plugin.
pub const HOST_NAMESPACE: &str = "extism:host/user";

#[extism_pdk::host_fn]
extern "ExtismHost" {
    pub(crate) fn secret_protect(req: String) -> String;
    pub(crate) fn secret_unprotect(req: String) -> String;
    pub(crate) fn audit_write(req: String) -> String;
    pub(crate) fn issue_raise(req: String) -> String;
    pub(crate) fn issue_clear(req: String) -> String;
    pub(crate) fn http_fetch(req: String) -> String;
    pub(crate) fn devices_list(req: String) -> String;
    pub(crate) fn devices_get(req: String) -> String;
    pub(crate) fn devices_control(req: String) -> String;
    pub(crate) fn device_emit_state(req: String) -> String;
    pub(crate) fn device_emit_availability(req: String) -> String;
    pub(crate) fn device_emit_removed(req: String) -> String;
    pub(crate) fn device_emit_discovered(req: String) -> String;
    pub(crate) fn device_meta_get(req: String) -> String;
    pub(crate) fn device_meta_set(req: String) -> String;
    pub(crate) fn device_meta_delete(req: String) -> String;
    pub(crate) fn scenes_list(req: String) -> String;
    pub(crate) fn scenes_activate(req: String) -> String;
    pub(crate) fn settings_get(req: String) -> String;
    pub(crate) fn settings_set(req: String) -> String;
    pub(crate) fn storage_get(req: String) -> String;
    pub(crate) fn storage_put(req: String) -> String;
    pub(crate) fn storage_delete(req: String) -> String;
    pub(crate) fn storage_exists(req: String) -> String;
    pub(crate) fn cache_get(req: String) -> String;
    pub(crate) fn cache_set(req: String) -> String;
    pub(crate) fn cache_remove(req: String) -> String;
    pub(crate) fn cache_get_delete(req: String) -> String;
    pub(crate) fn mqtt_publish(req: String) -> String;
    pub(crate) fn plugins_get_peers(req: String) -> String;
    pub(crate) fn plugins_invoke(req: String) -> String;
    pub(crate) fn users_push_list(req: String) -> String;
    pub(crate) fn users_push_delete(req: String) -> String;
    pub(crate) fn oauth_client_get_token(req: String) -> String;
}

/// The deserialized response envelope, before we split it into Ok/Err.
#[derive(Debug, Deserialize)]
struct Envelope {
    ok: bool,
    #[serde(default)]
    value: Value,
    #[serde(default)]
    error: Option<String>,
    #[serde(default)]
    code: Option<String>,
    #[serde(default)]
    message: Option<String>,
}

/// The signature of a raw capability import after the `#[host_fn]` macro: it
/// takes the request JSON `String` and returns the response-envelope JSON
/// `String` (or an `extism_pdk::Error` if the marshalling/host call failed).
pub(crate) type CapabilityFn = unsafe fn(String) -> Result<String, extism_pdk::Error>;

/// Perform a capability call against a raw host import and decode the envelope.
///
/// 1. serialize `request` to a JSON string,
/// 2. call the host function (the macro handles the alloc/call/read/free),
/// 3. parse the envelope and either deserialize `value` into `T` (on `ok:true`)
///    or map the machine `error` to a [`HostError`] (on `ok:false`).
///
/// `request` is any `Serialize` value (use `serde_json::json!({})` for the empty
/// request). `T` is the expected shape of `value`.
pub(crate) fn call_capability<R, T>(host_fn: CapabilityFn, request: &R) -> Result<T, HostError>
where
    R: serde::Serialize,
    T: DeserializeOwned,
{
    let req_json =
        serde_json::to_string(request).map_err(|e| HostError::Sdk(format!("request encode: {e}")))?;

    let resp_json = unsafe { host_fn(req_json) }
        .map_err(|e| HostError::Sdk(format!("host call failed: {e}")))?;

    decode_response::<T>(&resp_json)
}

/// Decode the envelope JSON into `T` (or a [`HostError`]).
fn decode_response<T>(resp_json: &str) -> Result<T, HostError>
where
    T: DeserializeOwned,
{
    if resp_json.is_empty() {
        return Err(HostError::Sdk("host returned an empty response".into()));
    }

    let env: Envelope = serde_json::from_str(resp_json)
        .map_err(|e| HostError::Sdk(format!("envelope decode: {e}")))?;

    if env.ok {
        serde_json::from_value::<T>(env.value)
            .map_err(|e| HostError::Sdk(format!("value decode: {e}")))
    } else {
        Err(map_error(env.error, env.code, env.message))
    }
}

/// Map the envelope's machine `error` value onto a typed [`HostError`].
fn map_error(error: Option<String>, code: Option<String>, message: Option<String>) -> HostError {
    match error.as_deref() {
        Some("permission_denied") => HostError::PermissionDenied { code, message },
        Some("invalid_request") => HostError::InvalidRequest { message },
        Some("host_error") => HostError::HostError { message },
        Some("not_supported") => HostError::NotSupported { message },
        Some(other) => HostError::Unknown {
            error: other.to_string(),
            message,
        },
        None => HostError::Sdk("envelope had ok:false but no error field".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decodes_ok_value() {
        let v: Value = decode_response(r#"{"ok":true,"value":{"a":1}}"#).unwrap();
        assert_eq!(v["a"], 1);
    }

    #[test]
    fn decodes_ok_null_into_unit() {
        let _: () = decode_response(r#"{"ok":true,"value":null}"#).unwrap();
        let _: () = decode_response(r#"{"ok":true}"#).unwrap();
    }

    #[test]
    fn maps_permission_denied_with_code() {
        let err: HostError = decode_response::<Value>(
            r#"{"ok":false,"error":"permission_denied","code":"http.outbound","message":"nope"}"#,
        )
        .unwrap_err();
        assert!(err.is_permission_denied());
        assert_eq!(err.permission_code(), Some("http.outbound"));
        assert_eq!(err.message(), Some("nope"));
    }

    #[test]
    fn maps_known_errors() {
        assert!(matches!(
            decode_response::<Value>(r#"{"ok":false,"error":"invalid_request"}"#).unwrap_err(),
            HostError::InvalidRequest { .. }
        ));
        assert!(matches!(
            decode_response::<Value>(r#"{"ok":false,"error":"host_error"}"#).unwrap_err(),
            HostError::HostError { .. }
        ));
        assert!(matches!(
            decode_response::<Value>(r#"{"ok":false,"error":"not_supported"}"#).unwrap_err(),
            HostError::NotSupported { .. }
        ));
    }

    #[test]
    fn unknown_error_is_preserved() {
        let err = decode_response::<Value>(r#"{"ok":false,"error":"future_error"}"#).unwrap_err();
        match err {
            HostError::Unknown { error, .. } => assert_eq!(error, "future_error"),
            other => panic!("expected Unknown, got {other:?}"),
        }
    }

    #[test]
    fn empty_response_is_sdk_error() {
        assert!(matches!(
            decode_response::<Value>("").unwrap_err(),
            HostError::Sdk(_)
        ));
    }
}
