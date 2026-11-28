//! Ergonomic wrappers over the Reeve host capabilities.
//!
//! Each function performs the alloc/call/read/free memory dance (via
//! [`crate::envelope::call_capability`]) and maps the `ok:false` envelope to a
//! [`HostError`], with [`HostError::PermissionDenied`] distinguishable.
//!
//! The capability table this module implements (host-function name -> gate ->
//! request JSON -> response value JSON) is fixed by the `reeve:plugin@1.0.0`
//! ABI; this module does not add to it.
//!
//! | wrapper | host fn | gate | value |
//! |---|---|---|---|
//! | [`log`] / [`log_level`] | `log` | baseline | (fire-and-forget) |
//! | [`secret_protect`] | `secret_protect` | baseline | `{protectedB64}` |
//! | [`secret_unprotect`] | `secret_unprotect` | baseline | `{dataB64}` |
//! | [`audit_write`] | `audit_write` | baseline | null |
//! | [`issue_raise`] | `issue_raise` | baseline | null |
//! | [`issue_clear`] | `issue_clear` | baseline | null |
//! | [`http_fetch`] | `http_fetch` | `http.outbound` | `{status,headers,bodyB64}` |
//! | [`devices_list`] | `devices_list` | `devices.read` | `[TypedDeviceSummary]` |
//! | [`devices_get`] | `devices_get` | `devices.read` | `TypedDeviceDetail \| null` |
//! | [`devices_control`] | `devices_control` | `devices.control` | `DeviceCommandResponse` |
//! | [`device_emit_discovered`] / [`device_emit_unknown`] | `device_emit_discovered` | baseline | null |
//! | [`device_emit_state`] | `device_emit_state` | baseline | null |
//! | [`device_emit_availability`] | `device_emit_availability` | baseline | null |
//! | [`device_emit_removed`] | `device_emit_removed` | baseline | null |
//! | [`device_meta_get`] | `device_meta_get` | `devices.read` | `{metadata}` \| absent |
//! | [`device_meta_set`] | `device_meta_set` | `devices.read` | null |
//! | [`device_meta_delete`] | `device_meta_delete` | `devices.read` | null |
//! | [`scenes_list`] | `scenes_list` | `scenes.control` | `[SceneSummary]` |
//! | [`scenes_activate`] | `scenes_activate` | `scenes.control` | null |
//! | [`settings_get`] | `settings_get` | `settings` | `{value: String\|null}` |
//! | [`settings_set`] | `settings_set` | `settings` | null |
//! | [`storage_get`] | `storage_get` | `storage` | `{dataB64: String\|null}` |
//! | [`storage_put`] | `storage_put` | `storage` | null |
//! | [`storage_delete`] | `storage_delete` | `storage` | `{value: bool}` |
//! | [`storage_exists`] | `storage_exists` | `storage` | `{value: bool}` |
//! | [`cache_get`] | `cache_get` | `cache` | `{value: String\|null}` |
//! | [`cache_set`] | `cache_set` | `cache` | `{value: bool}` |
//! | [`cache_remove`] | `cache_remove` | `cache` | `{value: bool}` |
//! | [`cache_get_delete`] | `cache_get_delete` | `cache` | `{value: String\|null}` |
//! | [`mqtt_publish`] | `mqtt_publish` | `mqtt.outbound` | `{value: bool}` |
//! | [`plugins_get_peers`] | `plugins_get_peers` | `plugins.invoke` | `[PeerPluginRef]` |
//! | [`plugins_invoke`] | `plugins_invoke` | `plugins.invoke` | `<JSON reply>` |
//! | [`users_push_list`] | `users_push_list` | `users.push` | `[PushDeviceInfo]` |
//! | [`users_push_delete`] | `users_push_delete` | `users.push` | null |
//! | [`oauth_client_get_token`] | `oauth_client_get_token` | `oauth.client` | `OAuthClientTokenSet \| null` |

use std::collections::BTreeMap;

use base64::engine::general_purpose::STANDARD as B64;
use base64::Engine as _;
use extism_pdk::Memory;
use serde::{Deserialize, Serialize};
use serde_json::json;

use crate::envelope::{self, call_capability};
use crate::error::{HostError, HostResult};

/// Log levels, mirroring the .NET `LogLevel` ordinal the host expects
/// (0=Trace .. 5=Critical). The `log` host function takes this ordinal.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u64)]
pub enum LogLevel {
    Trace = 0,
    Debug = 1,
    Information = 2,
    Warning = 3,
    Error = 4,
    Critical = 5,
}

#[link(wasm_import_module = "extism:host/user")]
extern "C" {
    #[link_name = "log"]
    fn raw_log(level: u64, msg_offset: u64);
}

/// Emit a log record at `level`. Fire-and-forget: the host returns nothing and
/// any transport failure is swallowed (logging must never break a plugin).
pub fn log_level(level: LogLevel, message: &str) {
    let mem = match Memory::from_bytes(message.as_bytes()) {
        Ok(m) => m,
        Err(_) => return,
    };
    unsafe { raw_log(level as u64, mem.offset()) };
    drop(mem);
}

/// Log at [`LogLevel::Information`].
pub fn log(message: &str) {
    log_level(LogLevel::Information, message);
}

#[derive(Serialize)]
struct SecretProtectReq {
    #[serde(rename = "dataB64")]
    data_b64: String,
}

#[derive(Deserialize)]
struct SecretProtectResp {
    #[serde(rename = "protectedB64")]
    protected_b64: String,
}

#[derive(Serialize)]
struct SecretUnprotectReq {
    #[serde(rename = "protectedB64")]
    protected_b64: String,
}

#[derive(Deserialize)]
struct SecretUnprotectResp {
    #[serde(rename = "dataB64")]
    data_b64: String,
}

/// Protect `data` under this instance's host-side key. The plaintext bytes are
/// base64-encoded onto the wire internally; you pass and receive raw bytes. The
/// returned "protected" blob is opaque ciphertext you may persist; recover it
/// with [`secret_unprotect`].
pub fn secret_protect(data: &[u8]) -> HostResult<Vec<u8>> {
    let req = SecretProtectReq {
        data_b64: B64.encode(data),
    };
    let resp: SecretProtectResp =
        call_capability(envelope::secret_protect, &req)?;
    B64.decode(resp.protected_b64.as_bytes())
        .map_err(|e| HostError::Sdk(format!("protectedB64 decode: {e}")))
}

/// Recover the plaintext bytes from a blob previously returned by
/// [`secret_protect`] on this instance.
pub fn secret_unprotect(protected: &[u8]) -> HostResult<Vec<u8>> {
    let req = SecretUnprotectReq {
        protected_b64: B64.encode(protected),
    };
    let resp: SecretUnprotectResp =
        call_capability(envelope::secret_unprotect, &req)?;
    B64.decode(resp.data_b64.as_bytes())
        .map_err(|e| HostError::Sdk(format!("dataB64 decode: {e}")))
}

/// Append a structured audit record. The actor is fixed host-side to this
/// plugin instance. `metadata` is an optional JSON object.
///
/// Returns `Ok(())` on success.
pub fn audit_write(
    action: &str,
    entity_type: &str,
    entity_id: Option<&str>,
    metadata: Option<&serde_json::Value>,
) -> HostResult<()> {
    let req = json!({
        "action": action,
        "entityType": entity_type,
        "entityId": entity_id,
        "metadata": metadata,
    });
    call_capability::<_, ()>(envelope::audit_write, &req)
}

/// Severity for [`issue_raise`], mirroring the host `IssueSeverity` names.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
pub enum IssueSeverity {
    Info,
    Warning,
    Error,
    Critical,
}

/// A repair issue to raise. Use the builder-ish struct literal; `code` and
/// `message` are required, the rest are optional.
#[derive(Debug, Default)]
pub struct Issue<'a> {
    /// Stable issue code for this plugin (also the key [`issue_clear`] clears).
    pub code: &'a str,
    /// Human-readable description of the problem.
    pub message: &'a str,
    /// Optional short hint on how to fix it.
    pub fix_hint: Option<&'a str>,
    /// Optional id of a repair flow the host can offer to run.
    pub repair_flow_id: Option<&'a str>,
    /// Optional structured metadata (a JSON object).
    pub metadata: Option<&'a serde_json::Value>,
}

/// Raise (or update) an operational repair issue for this plugin.
pub fn issue_raise(issue: &Issue<'_>, severity: IssueSeverity) -> HostResult<()> {
    let req = json!({
        "code": issue.code,
        "severity": severity,
        "message": issue.message,
        "fixHint": issue.fix_hint,
        "repairFlowId": issue.repair_flow_id,
        "metadata": issue.metadata,
    });
    call_capability::<_, ()>(envelope::issue_raise, &req)
}

/// Clear a previously-raised issue by its `code`.
pub fn issue_clear(code: &str) -> HostResult<()> {
    let req = json!({ "code": code });
    call_capability::<_, ()>(envelope::issue_clear, &req)
}

/// A typed HTTP request for [`http_fetch`]. Build it with [`HttpRequest::new`]
/// and the chaining helpers; the body is held as raw bytes and base64-encoded
/// onto the wire internally.
#[derive(Debug, Clone)]
pub struct HttpRequest {
    /// HTTP method, e.g. `"GET"`, `"POST"`.
    pub method: String,
    /// Absolute request URL. Egress is SSRF-guarded host-side.
    pub url: String,
    /// Request headers (lower-cased names recommended).
    pub headers: BTreeMap<String, String>,
    /// Raw request body bytes (empty for none).
    pub body: Vec<u8>,
    /// Optional client-side timeout in milliseconds.
    pub timeout_ms: Option<u32>,
}

impl HttpRequest {
    /// A request with the given method + URL, no headers, no body.
    pub fn new(method: impl Into<String>, url: impl Into<String>) -> Self {
        HttpRequest {
            method: method.into(),
            url: url.into(),
            headers: BTreeMap::new(),
            body: Vec::new(),
            timeout_ms: None,
        }
    }

    /// Shorthand for a `GET`.
    pub fn get(url: impl Into<String>) -> Self {
        Self::new("GET", url)
    }

    /// Shorthand for a `POST`.
    pub fn post(url: impl Into<String>) -> Self {
        Self::new("POST", url)
    }

    /// Add/replace a header.
    pub fn header(mut self, name: impl Into<String>, value: impl Into<String>) -> Self {
        self.headers.insert(name.into(), value.into());
        self
    }

    /// Set the raw body bytes.
    pub fn body(mut self, body: impl Into<Vec<u8>>) -> Self {
        self.body = body.into();
        self
    }

    /// Set a JSON body and the `content-type: application/json` header.
    pub fn json_body(mut self, value: &serde_json::Value) -> Result<Self, HostError> {
        let bytes =
            serde_json::to_vec(value).map_err(|e| HostError::Sdk(format!("json body: {e}")))?;
        self.body = bytes;
        self.headers
            .insert("content-type".into(), "application/json".into());
        Ok(self)
    }

    /// Set the timeout.
    pub fn timeout_ms(mut self, ms: u32) -> Self {
        self.timeout_ms = Some(ms);
        self
    }
}

/// A typed HTTP response from [`http_fetch`]. The body is decoded from the
/// envelope's base64 into raw bytes for you.
#[derive(Debug, Clone)]
pub struct HttpResponse {
    /// HTTP status code.
    pub status: u16,
    /// Response headers.
    pub headers: BTreeMap<String, String>,
    /// Raw response body bytes.
    pub body: Vec<u8>,
}

impl HttpResponse {
    /// `true` for a 2xx status.
    pub fn is_success(&self) -> bool {
        (200..300).contains(&self.status)
    }

    /// The body as a UTF-8 string (lossy).
    pub fn text(&self) -> String {
        String::from_utf8_lossy(&self.body).into_owned()
    }
}

#[derive(Serialize)]
struct HttpFetchReqWire {
    method: String,
    url: String,
    headers: BTreeMap<String, String>,
    #[serde(rename = "bodyB64")]
    body_b64: String,
    #[serde(rename = "timeoutMs", skip_serializing_if = "Option::is_none")]
    timeout_ms: Option<u32>,
}

#[derive(Deserialize)]
struct HttpFetchRespWire {
    status: u16,
    #[serde(default)]
    headers: BTreeMap<String, String>,
    #[serde(rename = "bodyB64", default)]
    body_b64: String,
}

/// Perform an outbound HTTP request via the host. Gated by `http.outbound`:
/// when ungranted this returns [`HostError::PermissionDenied`] with
/// `code = Some("http.outbound")`.
///
/// Egress is SSRF-guarded host-side (loopback / private / link-local / metadata
/// blocked, DNS-rebind-safe).
pub fn http_fetch(request: &HttpRequest) -> HostResult<HttpResponse> {
    let wire = HttpFetchReqWire {
        method: request.method.clone(),
        url: request.url.clone(),
        headers: request.headers.clone(),
        body_b64: B64.encode(&request.body),
        timeout_ms: request.timeout_ms,
    };
    let resp: HttpFetchRespWire = call_capability(envelope::http_fetch, &wire)?;
    let body = B64
        .decode(resp.body_b64.as_bytes())
        .map_err(|e| HostError::Sdk(format!("response bodyB64 decode: {e}")))?;
    Ok(HttpResponse {
        status: resp.status,
        headers: resp.headers,
        body,
    })
}

/// An opaque canonical-JSON device payload. The host is the schema authority for
/// `TypedDeviceSummaryResponse` / `TypedDeviceDetailResponse` /
/// `DeviceCommandResponse`, so the SDK carries these verbatim as JSON text
/// rather than re-modelling (and drifting from) the host contracts.
///
/// Wraps a [`serde_json::Value`]; use [`RawJson::as_value`] / [`RawJson::to_string`]
/// to inspect or re-serialize.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct RawJson(pub serde_json::Value);

impl RawJson {
    /// Borrow the underlying JSON value.
    pub fn as_value(&self) -> &serde_json::Value {
        &self.0
    }

    /// Serialize back to a canonical JSON string.
    pub fn to_json_string(&self) -> String {
        self.0.to_string()
    }
}

/// List devices visible to this plugin. Gated by `devices.read`.
///
/// Each element is an opaque canonical `TypedDeviceSummaryResponse` JSON
/// document. Ungranted -> [`HostError::PermissionDenied`] (`code =
/// Some("devices.read")`).
pub fn devices_list() -> HostResult<Vec<RawJson>> {
    call_capability(envelope::devices_list, &json!({}))
}

/// Fetch one device's detail by id. Gated by `devices.read`.
///
/// Returns `Ok(None)` when the device does not exist / is not visible; otherwise
/// an opaque canonical `TypedDeviceDetailResponse` JSON document.
pub fn devices_get(device_id: &str) -> HostResult<Option<RawJson>> {
    let req = json!({ "deviceId": device_id });
    call_capability(envelope::devices_get, &req)
}

/// Send a canonical command to a device. Gated by `devices.control`.
///
/// `command` is a canonical `CanonicalDeviceCommandRequest` JSON value; the
/// return is a canonical `DeviceCommandResponse` JSON document. An out-of-scope
/// device id yields [`HostError::PermissionDenied`].
pub fn devices_control(
    device_id: &str,
    command: &serde_json::Value,
) -> HostResult<RawJson> {
    let req = json!({ "deviceId": device_id, "command": command });
    call_capability(envelope::devices_control, &req)
}

/// Push a new canonical state document for a virtual device back to the host.
/// Baseline (no manifest gate required).
///
/// `state_json` must be a **serialized JSON string** (the host re-parses it): the canonical device
/// record named by its `type`, e.g. `{"type":"Switch","channels":[{"index":1,"isOn":true}]}`.
/// A document with no `type` is stored as raw state and gives the device no canonical state.
///
/// The host silently ignores the call if `device_source_id` is unknown or not
/// owned by this plugin instance.
pub fn device_emit_state(device_source_id: &str, state_json: &str) -> HostResult<()> {
    let req = json!({
        "deviceSourceId": device_source_id,
        "stateJson": state_json,
    });
    call_capability::<_, ()>(envelope::device_emit_state, &req)
}

/// Push an availability (online/offline) change for a virtual device back to
/// the host. Baseline (no manifest gate required).
pub fn device_emit_availability(device_source_id: &str, online: bool) -> HostResult<()> {
    let req = json!({
        "deviceSourceId": device_source_id,
        "online": online,
    });
    call_capability::<_, ()>(envelope::device_emit_availability, &req)
}

/// Notify the host that a virtual device has been removed. Baseline (no
/// manifest gate required).
pub fn device_emit_removed(device_source_id: &str) -> HostResult<()> {
    let req = json!({ "deviceSourceId": device_source_id });
    call_capability::<_, ()>(envelope::device_emit_removed, &req)
}

/// One raw, unmapped device property carried by [`device_emit_unknown`].
///
/// Mirrors the host `DiscoveredUnmappedProperty` contract verbatim (the canonical
/// raw escape hatch a native driver uses for an unmapped device — NOT an invented
/// shape). `value_type` is a free-form type hint (e.g. `"number"`, `"bool"`,
/// `"string"`); `is_controllable` declares whether the property can be commanded.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredProperty {
    pub key: String,
    pub display_name: String,
    pub is_controllable: bool,
    pub value_type: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub current_value: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub allowed_values: Option<Vec<String>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub unit: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub description: Option<String>,
}

impl DiscoveredProperty {
    /// A read-only property carrying a current value and an optional unit.
    pub fn read_only(
        key: impl Into<String>,
        display_name: impl Into<String>,
        value_type: impl Into<String>,
        current_value: impl Into<String>,
    ) -> Self {
        DiscoveredProperty {
            key: key.into(),
            display_name: display_name.into(),
            is_controllable: false,
            value_type: value_type.into(),
            current_value: Some(current_value.into()),
            allowed_values: None,
            unit: None,
            description: None,
        }
    }

    /// Attach a unit (chaining).
    pub fn with_unit(mut self, unit: impl Into<String>) -> Self {
        self.unit = Some(unit.into());
        self
    }
}

/// A toggle/on-off feature (host `DiscoveredToggleFeature`).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredToggleFeature {
    pub state_key: String,
    pub display_name: String,
    pub is_controllable: bool,
}
/// A numeric feature with optional range/step/unit (host `DiscoveredNumericFeature`).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredNumericFeature {
    pub state_key: String,
    pub display_name: String,
    pub is_controllable: bool,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub min_value: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub max_value: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub step: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub unit: Option<String>,
}
/// An enum feature with its allowed values (host `DiscoveredEnumFeature`).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredEnumFeature {
    pub state_key: String,
    pub display_name: String,
    pub is_controllable: bool,
    pub allowed_values: Vec<String>,
}
/// A free-text feature (host `DiscoveredTextFeature`).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredTextFeature {
    pub state_key: String,
    pub display_name: String,
    pub is_controllable: bool,
}
/// An RGB colour feature (host `DiscoveredColorFeature`).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredColorFeature {
    pub red_key: String,
    pub green_key: String,
    pub blue_key: String,
    pub display_name: String,
    pub is_controllable: bool,
}
/// One channel of a multi-gang switch/outlet (host `DiscoveredSwitchChannel`).
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DiscoveredSwitchChannel {
    pub index: i32,
    pub name: String,
    pub state_key: String,
    pub is_controllable: bool,
}

/// Announce (register) a **fully-typed** device the plugin discovered, so the host starts tracking it with
/// canonical capabilities (HA-parity). Baseline (no manifest gate required).
///
/// `device_kind` is the closed discriminator naming the device class — `"light"`, `"sensor"`, `"switch"`,
/// `"outlet"`, `"climate"`, `"cover"`, `"lock"`, `"fan"`, `"mediaPlayer"`, `"vacuum"`, … (see the host
/// `TypedDiscoveredDevice` hierarchy). `features` is a JSON object of that class's canonical feature fields,
/// built from the `Discovered*Feature` structs above (e.g. for a light:
/// `serde_json::json!({ "state": toggle, "brightness": numeric })`). A subsequent [`device_emit_state`] for
/// an unregistered source is a no-op, so a driver must call this first. A blank `friendly_name` falls back
/// to `source_id`. For a genuinely unmapped device use [`device_emit_unknown`].
pub fn device_emit_discovered(
    device_kind: &str,
    source_id: &str,
    friendly_name: Option<&str>,
    source_topic: Option<&str>,
    features: serde_json::Value,
) -> HostResult<()> {
    let mut obj = match features {
        serde_json::Value::Object(m) => m,
        _ => serde_json::Map::new(),
    };
    obj.insert("deviceKind".into(), json!(device_kind));
    obj.insert("sourceId".into(), json!(source_id));
    if let Some(f) = friendly_name {
        obj.insert("friendlyName".into(), json!(f));
    }
    if let Some(t) = source_topic {
        obj.insert("sourceTopic".into(), json!(t));
    }
    call_capability::<_, ()>(envelope::device_emit_discovered, &serde_json::Value::Object(obj))
}

/// Announce a device via the canonical **raw escape hatch** (`deviceKind = "unknown"`): the host registers a
/// `DiscoveredUnknownDevice` carrying the supplied [`DiscoveredProperty`] items (the SAME contract a native
/// driver uses for an unmapped device). Prefer [`device_emit_discovered`] with a real `device_kind` whenever
/// the device fits a canonical class. Baseline; a blank `friendly_name` falls back to `source_id`.
pub fn device_emit_unknown(
    source_id: &str,
    friendly_name: Option<&str>,
    source_topic: Option<&str>,
    properties: &[DiscoveredProperty],
) -> HostResult<()> {
    let req = json!({
        "deviceKind": "unknown",
        "sourceId": source_id,
        "friendlyName": friendly_name,
        "sourceTopic": source_topic,
        "unmappedProperties": properties,
    });
    call_capability::<_, ()>(envelope::device_emit_discovered, &req)
}

#[derive(Deserialize)]
struct DeviceMetaGetResp {
    #[serde(default)]
    metadata: Option<serde_json::Value>,
}

/// Fetch the metadata object attached to `device_id`. Gated by `devices.read`.
///
/// Returns `Ok(None)` when no metadata has been set yet; `Ok(Some(raw))` wraps
/// the raw metadata JSON object (a [`RawJson`]).
pub fn device_meta_get(device_id: &str) -> HostResult<Option<RawJson>> {
    let req = json!({ "deviceId": device_id });
    let resp: DeviceMetaGetResp = call_capability(envelope::device_meta_get, &req)?;
    Ok(resp.metadata.map(RawJson))
}

/// Set (replace) the metadata object attached to `device_id`. Gated by
/// `devices.read`.
///
/// `metadata` must be a JSON **object** (`serde_json::Value::Object`).
pub fn device_meta_set(device_id: &str, metadata: &serde_json::Value) -> HostResult<()> {
    let req = json!({ "deviceId": device_id, "metadata": metadata });
    call_capability::<_, ()>(envelope::device_meta_set, &req)
}

/// Delete the metadata attached to `device_id`. Gated by `devices.read`.
pub fn device_meta_delete(device_id: &str) -> HostResult<()> {
    let req = json!({ "deviceId": device_id });
    call_capability::<_, ()>(envelope::device_meta_delete, &req)
}

/// List all scenes visible to this plugin. Gated by `scenes.control`.
///
/// Each element is an opaque `SceneSummary` JSON document (the host is the
/// schema authority) wrapped in a [`RawJson`].
pub fn scenes_list() -> HostResult<Vec<RawJson>> {
    call_capability(envelope::scenes_list, &json!({}))
}

/// Activate a scene by id. Gated by `scenes.control`.
pub fn scenes_activate(scene_id: &str) -> HostResult<()> {
    let req = json!({ "sceneId": scene_id });
    call_capability::<_, ()>(envelope::scenes_activate, &req)
}

#[derive(Deserialize)]
struct SettingsGetResp {
    value: Option<String>,
}

/// Read a plugin setting. Gated by `settings`.
///
/// Returns `Ok(None)` when the setting has not been set.
pub fn settings_get(integration_key: &str, setting_key: &str) -> HostResult<Option<String>> {
    let req = json!({
        "integrationKey": integration_key,
        "settingKey": setting_key,
    });
    let resp: SettingsGetResp = call_capability(envelope::settings_get, &req)?;
    Ok(resp.value)
}

/// Write a plugin setting. Gated by `settings`.
pub fn settings_set(
    integration_key: &str,
    setting_key: &str,
    value: &str,
) -> HostResult<()> {
    let req = json!({
        "integrationKey": integration_key,
        "settingKey": setting_key,
        "value": value,
    });
    call_capability::<_, ()>(envelope::settings_set, &req)
}

#[derive(Deserialize)]
struct StorageGetResp {
    #[serde(rename = "dataB64")]
    data_b64: Option<String>,
}

#[derive(Deserialize)]
struct StorageBoolResp {
    value: bool,
}

/// Retrieve a blob from plugin-scoped storage. Gated by `storage`.
///
/// Returns `Ok(None)` when the key does not exist; `Ok(Some(bytes))` with the
/// decoded raw bytes on success.
pub fn storage_get(key: &str) -> HostResult<Option<Vec<u8>>> {
    let req = json!({ "key": key });
    let resp: StorageGetResp = call_capability(envelope::storage_get, &req)?;
    match resp.data_b64 {
        None => Ok(None),
        Some(b64) => {
            let bytes = B64
                .decode(b64.as_bytes())
                .map_err(|e| HostError::Sdk(format!("storage dataB64 decode: {e}")))?;
            Ok(Some(bytes))
        }
    }
}

/// Store a blob in plugin-scoped storage. Gated by `storage`.
///
/// `data` is the raw bytes to persist; base64 encoding is handled internally.
pub fn storage_put(key: &str, data: &[u8]) -> HostResult<()> {
    let req = json!({
        "key": key,
        "dataB64": B64.encode(data),
    });
    call_capability::<_, ()>(envelope::storage_put, &req)
}

/// Delete a key from plugin-scoped storage. Gated by `storage`.
///
/// Returns `true` if the key existed and was deleted, `false` if it was absent.
pub fn storage_delete(key: &str) -> HostResult<bool> {
    let req = json!({ "key": key });
    let resp: StorageBoolResp = call_capability(envelope::storage_delete, &req)?;
    Ok(resp.value)
}

/// Check whether a key exists in plugin-scoped storage. Gated by `storage`.
pub fn storage_exists(key: &str) -> HostResult<bool> {
    let req = json!({ "key": key });
    let resp: StorageBoolResp = call_capability(envelope::storage_exists, &req)?;
    Ok(resp.value)
}

#[derive(Deserialize)]
struct CacheValueResp {
    value: Option<String>,
}

#[derive(Deserialize)]
struct CacheBoolResp {
    value: bool,
}

/// Get a cached value. Gated by `cache`.
///
/// Returns `Ok(None)` when the key does not exist.
pub fn cache_get(key: &str) -> HostResult<Option<String>> {
    let req = json!({ "key": key });
    let resp: CacheValueResp = call_capability(envelope::cache_get, &req)?;
    Ok(resp.value)
}

/// Set a cached value with an optional TTL. Gated by `cache`.
///
/// `ttl_seconds` of `0` means no expiry (the host clamps to a 30-day maximum).
/// Returns `Ok(true)` when the value was stored.
pub fn cache_set(key: &str, value: &str, ttl_seconds: u64) -> HostResult<bool> {
    let req = json!({
        "key": key,
        "value": value,
        "ttlSeconds": ttl_seconds,
    });
    let resp: CacheBoolResp = call_capability(envelope::cache_set, &req)?;
    Ok(resp.value)
}

/// Remove a cached value. Gated by `cache`.
///
/// Returns `Ok(true)` when a value was removed (the host reports success
/// regardless of whether the key previously existed).
pub fn cache_remove(key: &str) -> HostResult<bool> {
    let req = json!({ "key": key });
    let resp: CacheBoolResp = call_capability(envelope::cache_remove, &req)?;
    Ok(resp.value)
}

/// Atomically get-and-delete a cached value. Gated by `cache`.
///
/// Returns `Ok(None)` when the key does not exist; otherwise the (now-deleted)
/// value.
pub fn cache_get_delete(key: &str) -> HostResult<Option<String>> {
    let req = json!({ "key": key });
    let resp: CacheValueResp = call_capability(envelope::cache_get_delete, &req)?;
    Ok(resp.value)
}

#[derive(Deserialize)]
struct MqttBoolResp {
    value: bool,
}

/// Publish a message over the host-managed MQTT connection. Gated by `mqtt.outbound`.
///
/// `qos` is the MQTT QoS level (0/1/2). The broker is configured host-side, so a
/// plugin only supplies `topic`/`payload`/`qos`/`retain`. Returns `Ok(true)` when
/// the host accepted the publish.
pub fn mqtt_publish(topic: &str, payload: &str, qos: u8, retain: bool) -> HostResult<bool> {
    let req = json!({
        "topic": topic,
        "payload": payload,
        "qos": qos,
        "retain": retain,
    });
    let resp: MqttBoolResp = call_capability(envelope::mqtt_publish, &req)?;
    Ok(resp.value)
}

/// List all peer plugin instances visible to this plugin. Gated by
/// `plugins.invoke`.
///
/// Each element is an opaque `PeerPluginRef` JSON document (`{instanceId,
/// pluginTypeId}`) wrapped in a [`RawJson`].
pub fn plugins_get_peers() -> HostResult<Vec<RawJson>> {
    call_capability(envelope::plugins_get_peers, &json!({}))
}

/// Invoke a peer plugin BY TYPE and return its string reply. Gated by `plugins.invoke`.
///
/// `payload` and the reply are OPAQUE strings — their meaning is a contract between the two plugins (the
/// host neither defines nor inspects them). `instance_id` (an `instanceId` from [`plugins_get_peers`])
/// optionally narrows to one running instance; pass `None` when the type has a single instance.
///
/// Host errors: `not_supported` when no peer-callable instance of the type runs; `invalid_request` when the
/// type has more than one instance and no `instance_id` was given.
pub fn plugins_invoke(
    plugin_type_id: &str,
    payload: &str,
    instance_id: Option<&str>,
) -> HostResult<String> {
    let mut req = json!({
        "pluginTypeId": plugin_type_id,
        "payload": payload,
    });
    if let Some(id) = instance_id {
        req["instanceId"] = json!(id);
    }
    call_capability(envelope::plugins_invoke, &req)
}

/// List push-notification devices registered for `user_id`. Gated by
/// `users.push`.
///
/// Each element is an opaque `PushDeviceInfo` JSON document wrapped in a
/// [`RawJson`].
pub fn users_push_list(user_id: &str) -> HostResult<Vec<RawJson>> {
    let req = json!({ "userId": user_id });
    call_capability(envelope::users_push_list, &req)
}

/// Delete a push-notification device registration by `device_id`. Gated by
/// `users.push`.
pub fn users_push_delete(device_id: &str) -> HostResult<()> {
    let req = json!({ "deviceId": device_id });
    call_capability::<_, ()>(envelope::users_push_delete, &req)
}

/// A set of OAuth client tokens returned by [`oauth_client_get_token`].
///
/// Field names mirror the host `OAuthClientTokenSet` contract (camelCase on the
/// wire, snake_case in Rust). `expires_at` is an RFC 3339 timestamp string;
/// `scope_space_separated` is the granted scope string.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
pub struct OAuthClientTokenSet {
    /// The current access token.
    #[serde(rename = "accessToken")]
    pub access_token: String,
    /// The refresh token, if the provider issued one.
    #[serde(rename = "refreshToken")]
    pub refresh_token: Option<String>,
    /// RFC 3339 expiry timestamp of the access token.
    #[serde(rename = "expiresAt")]
    pub expires_at: String,
    /// Space-separated list of granted OAuth scopes.
    #[serde(rename = "scopeSpaceSeparated")]
    pub scope_space_separated: String,
}

/// Retrieve the OAuth client token set for `plugin_instance_id`. Gated by
/// `oauth.client`.
///
/// Returns `Ok(None)` when no token set is available (not yet authorized or
/// revoked); `Ok(Some(tokens))` otherwise.
pub fn oauth_client_get_token(plugin_instance_id: &str) -> HostResult<Option<OAuthClientTokenSet>> {
    let req = json!({ "pluginInstanceId": plugin_instance_id });
    call_capability(envelope::oauth_client_get_token, &req)
}
