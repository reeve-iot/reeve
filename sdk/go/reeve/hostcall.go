//go:build wasip1 || wasm || tinygo.wasm

// undefined. The plain name relies on the explicit `//go:build` tag only — matching
// A `//go:wasmimport` function CANNOT be used as a value (TinyGo/Go reject it with

package reeve

import (
	"encoding/json"

	"github.com/extism/go-pdk"
)

// never used as values (illegal for //go:wasmimport); the `host*` forwarders

//go:wasmimport extism:host/user log
func hostLog(level uint64, msgPtr uint64)

//go:wasmimport extism:host/user secret_protect
func wasmSecretProtect(reqPtr uint64) uint64

//go:wasmimport extism:host/user secret_unprotect
func wasmSecretUnprotect(reqPtr uint64) uint64

//go:wasmimport extism:host/user audit_write
func wasmAuditWrite(reqPtr uint64) uint64

//go:wasmimport extism:host/user issue_raise
func wasmIssueRaise(reqPtr uint64) uint64

//go:wasmimport extism:host/user issue_clear
func wasmIssueClear(reqPtr uint64) uint64

//go:wasmimport extism:host/user http_fetch
func wasmHTTPFetch(reqPtr uint64) uint64

//go:wasmimport extism:host/user devices_list
func wasmDevicesList(reqPtr uint64) uint64

//go:wasmimport extism:host/user devices_get
func wasmDevicesGet(reqPtr uint64) uint64

//go:wasmimport extism:host/user devices_control
func wasmDevicesControl(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_emit_state
func wasmDeviceEmitState(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_emit_availability
func wasmDeviceEmitAvailability(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_emit_removed
func wasmDeviceEmitRemoved(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_emit_discovered
func wasmDeviceEmitDiscovered(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_meta_get
func wasmDeviceMetaGet(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_meta_set
func wasmDeviceMetaSet(reqPtr uint64) uint64

//go:wasmimport extism:host/user device_meta_delete
func wasmDeviceMetaDelete(reqPtr uint64) uint64

//go:wasmimport extism:host/user scenes_list
func wasmScenesList(reqPtr uint64) uint64

//go:wasmimport extism:host/user scenes_activate
func wasmScenesActivate(reqPtr uint64) uint64

//go:wasmimport extism:host/user settings_get
func wasmSettingsGet(reqPtr uint64) uint64

//go:wasmimport extism:host/user settings_set
func wasmSettingsSet(reqPtr uint64) uint64

//go:wasmimport extism:host/user storage_get
func wasmStorageGet(reqPtr uint64) uint64

//go:wasmimport extism:host/user storage_put
func wasmStoragePut(reqPtr uint64) uint64

//go:wasmimport extism:host/user storage_delete
func wasmStorageDelete(reqPtr uint64) uint64

//go:wasmimport extism:host/user storage_exists
func wasmStorageExists(reqPtr uint64) uint64

//go:wasmimport extism:host/user cache_get
func wasmCacheGet(reqPtr uint64) uint64

//go:wasmimport extism:host/user cache_set
func wasmCacheSet(reqPtr uint64) uint64

//go:wasmimport extism:host/user cache_remove
func wasmCacheRemove(reqPtr uint64) uint64

//go:wasmimport extism:host/user cache_get_delete
func wasmCacheGetDelete(reqPtr uint64) uint64

//go:wasmimport extism:host/user mqtt_publish
func wasmMqttPublish(reqPtr uint64) uint64

//go:wasmimport extism:host/user plugins_get_peers
func wasmPluginsGetPeers(reqPtr uint64) uint64

//go:wasmimport extism:host/user plugins_invoke
func wasmPluginsInvoke(reqPtr uint64) uint64

//go:wasmimport extism:host/user users_push_list
func wasmUsersPushList(reqPtr uint64) uint64

//go:wasmimport extism:host/user users_push_delete
func wasmUsersPushDelete(reqPtr uint64) uint64

//go:wasmimport extism:host/user oauth_client_get_token
func wasmOAuthClientGetToken(reqPtr uint64) uint64

func hostSecretProtect(p uint64) uint64          { return wasmSecretProtect(p) }
func hostSecretUnprotect(p uint64) uint64        { return wasmSecretUnprotect(p) }
func hostAuditWrite(p uint64) uint64             { return wasmAuditWrite(p) }
func hostIssueRaise(p uint64) uint64             { return wasmIssueRaise(p) }
func hostIssueClear(p uint64) uint64             { return wasmIssueClear(p) }
func hostHTTPFetch(p uint64) uint64              { return wasmHTTPFetch(p) }
func hostDevicesList(p uint64) uint64            { return wasmDevicesList(p) }
func hostDevicesGet(p uint64) uint64             { return wasmDevicesGet(p) }
func hostDevicesControl(p uint64) uint64         { return wasmDevicesControl(p) }
func hostDeviceEmitState(p uint64) uint64        { return wasmDeviceEmitState(p) }
func hostDeviceEmitAvailability(p uint64) uint64 { return wasmDeviceEmitAvailability(p) }
func hostDeviceEmitRemoved(p uint64) uint64      { return wasmDeviceEmitRemoved(p) }
func hostDeviceEmitDiscovered(p uint64) uint64   { return wasmDeviceEmitDiscovered(p) }
func hostDeviceMetaGet(p uint64) uint64          { return wasmDeviceMetaGet(p) }
func hostDeviceMetaSet(p uint64) uint64          { return wasmDeviceMetaSet(p) }
func hostDeviceMetaDelete(p uint64) uint64       { return wasmDeviceMetaDelete(p) }
func hostScenesList(p uint64) uint64             { return wasmScenesList(p) }
func hostScenesActivate(p uint64) uint64         { return wasmScenesActivate(p) }
func hostSettingsGet(p uint64) uint64            { return wasmSettingsGet(p) }
func hostSettingsSet(p uint64) uint64            { return wasmSettingsSet(p) }
func hostStorageGet(p uint64) uint64             { return wasmStorageGet(p) }
func hostStoragePut(p uint64) uint64             { return wasmStoragePut(p) }
func hostStorageDelete(p uint64) uint64          { return wasmStorageDelete(p) }
func hostStorageExists(p uint64) uint64          { return wasmStorageExists(p) }
func hostCacheGet(p uint64) uint64               { return wasmCacheGet(p) }
func hostCacheSet(p uint64) uint64               { return wasmCacheSet(p) }
func hostCacheRemove(p uint64) uint64            { return wasmCacheRemove(p) }
func hostCacheGetDelete(p uint64) uint64         { return wasmCacheGetDelete(p) }
func hostMqttPublish(p uint64) uint64            { return wasmMqttPublish(p) }
func hostPluginsGetPeers(p uint64) uint64        { return wasmPluginsGetPeers(p) }
func hostPluginsInvoke(p uint64) uint64          { return wasmPluginsInvoke(p) }
func hostUsersPushList(p uint64) uint64          { return wasmUsersPushList(p) }
func hostUsersPushDelete(p uint64) uint64        { return wasmUsersPushDelete(p) }
func hostOAuthClientGetToken(p uint64) uint64    { return wasmOAuthClientGetToken(p) }

// hostFn is one of the ordinary host* forwarders above (NOT a //go:wasmimport stub,
func callHost(hostFn func(uint64) uint64, req any) (json.RawMessage, error) {
	reqBytes, err := json.Marshal(req)
	if err != nil {
		return nil, &Error{Reason: ErrInvalidRequestCode, Message: err.Error()}
	}

	reqMem := pdk.AllocateBytes(reqBytes)
	respOff := hostFn(reqMem.Offset())
	reqMem.Free()

	if respOff == 0 {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "no response from host"}
	}

	respMem := pdk.FindMemory(respOff)
	respBytes := respMem.ReadBytes()
	respMem.Free()

	return parseEnvelope(respBytes)
}
