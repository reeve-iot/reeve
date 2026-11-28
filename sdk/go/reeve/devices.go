//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// DevicesList returns the device summaries this plugin may read, each as a raw
// TypedDeviceSummary JSON document. Gated by "devices.read".
func DevicesList() ([]json.RawMessage, error) {
	val, err := callHost(hostDevicesList, struct{}{})
	if err != nil {
		return nil, err
	}
	var summaries []json.RawMessage
	if err := json.Unmarshal(val, &summaries); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode devices_list value: " + err.Error()}
	}
	return summaries, nil
}

// DevicesGet returns the raw TypedDeviceDetail JSON for deviceId, or (nil, nil)
// when the host reports the device as null (not found / out of scope). Gated by
// "devices.read".
func DevicesGet(deviceID string) (json.RawMessage, error) {
	req := struct {
		DeviceID string `json:"deviceId"`
	}{DeviceID: deviceID}

	val, err := callHost(hostDevicesGet, req)
	if err != nil {
		return nil, err
	}
	if len(val) == 0 || string(val) == "null" {
		return nil, nil
	}
	return val, nil
}

// DeviceCommandResponse JSON. command is a raw CanonicalDeviceCommandRequest JSON
// document (the SDK forwards it verbatim). Gated by "devices.control"; an
// out-of-scope device yields a permission_denied error.
func DevicesControl(deviceID string, command json.RawMessage) (json.RawMessage, error) {
	req := struct {
		DeviceID string          `json:"deviceId"`
		Command  json.RawMessage `json:"command"`
	}{DeviceID: deviceID, Command: command}

	val, err := callHost(hostDevicesControl, req)
	if err != nil {
		return nil, err
	}
	return val, nil
}
