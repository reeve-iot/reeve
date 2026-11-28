//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// DeviceMetaGet returns the raw metadata JSON blob attached to deviceID, or
// (nil, nil) when no metadata has been set (the host value is null/absent).
// Gated by "devices.read".
func DeviceMetaGet(deviceID string) (json.RawMessage, error) {
	req := struct {
		DeviceID string `json:"deviceId"`
	}{DeviceID: deviceID}

	val, err := callHost(hostDeviceMetaGet, req)
	if err != nil {
		return nil, err
	}

	var out struct {
		Metadata json.RawMessage `json:"metadata"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode device_meta_get value: " + err.Error()}
	}
	if len(out.Metadata) == 0 || string(out.Metadata) == "null" {
		return nil, nil
	}
	return out.Metadata, nil
}

// DeviceMetaSet writes an opaque JSON metadata blob to deviceID, replacing any
// existing metadata. Gated by "devices.read".
func DeviceMetaSet(deviceID string, metadata json.RawMessage) error {
	req := struct {
		DeviceID string          `json:"deviceId"`
		Metadata json.RawMessage `json:"metadata"`
	}{DeviceID: deviceID, Metadata: metadata}
	_, err := callHost(hostDeviceMetaSet, req)
	return err
}

// DeviceMetaDelete removes all metadata attached to deviceID.
// Gated by "devices.read".
func DeviceMetaDelete(deviceID string) error {
	req := struct {
		DeviceID string `json:"deviceId"`
	}{DeviceID: deviceID}
	_, err := callHost(hostDeviceMetaDelete, req)
	return err
}
