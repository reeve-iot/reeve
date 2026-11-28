//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// UsersPushList returns all registered push devices for userID, each as a
// raw PushDeviceInfo JSON document. Gated by "users.push".
func UsersPushList(userID string) ([]json.RawMessage, error) {
	req := struct {
		UserID string `json:"userId"`
	}{UserID: userID}

	val, err := callHost(hostUsersPushList, req)
	if err != nil {
		return nil, err
	}
	var devices []json.RawMessage
	if err := json.Unmarshal(val, &devices); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode users_push_list value: " + err.Error()}
	}
	return devices, nil
}

// UsersPushDelete revokes (deregisters) the push device identified by
// deviceID. Gated by "users.push".
func UsersPushDelete(deviceID string) error {
	req := struct {
		DeviceID string `json:"deviceId"`
	}{DeviceID: deviceID}
	_, err := callHost(hostUsersPushDelete, req)
	return err
}
