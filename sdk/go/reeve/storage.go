//go:build wasip1 || wasm || tinygo.wasm

package reeve

import (
	"encoding/base64"
	"encoding/json"
)

// StorageGet retrieves the value for key. Returns (nil, nil) when the key is
// absent (host value is null). Binary data is base64-decoded internally.
// Gated by "storage".
func StorageGet(key string) ([]byte, error) {
	req := struct {
		Key string `json:"key"`
	}{Key: key}

	val, err := callHost(hostStorageGet, req)
	if err != nil {
		return nil, err
	}

	var out struct {
		DataB64 *string `json:"dataB64"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode storage_get value: " + err.Error()}
	}
	if out.DataB64 == nil {
		return nil, nil
	}
	data, err := base64.StdEncoding.DecodeString(*out.DataB64)
	if err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode storage_get data: " + err.Error()}
	}
	return data, nil
}

// StoragePut writes data under key. Binary data is base64-encoded internally.
// Gated by "storage".
func StoragePut(key string, data []byte) error {
	req := struct {
		Key     string `json:"key"`
		DataB64 string `json:"dataB64"`
	}{Key: key, DataB64: base64.StdEncoding.EncodeToString(data)}
	_, err := callHost(hostStoragePut, req)
	return err
}

// StorageDelete removes the value for key. Returns true when a key was deleted,
// false when the key was absent. Gated by "storage".
func StorageDelete(key string) (bool, error) {
	req := struct {
		Key string `json:"key"`
	}{Key: key}

	val, err := callHost(hostStorageDelete, req)
	if err != nil {
		return false, err
	}

	var out struct {
		Value bool `json:"value"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return false, &Error{Reason: ErrHostErrorCode, Message: "decode storage_delete value: " + err.Error()}
	}
	return out.Value, nil
}

// StorageExists reports whether key is present in the store.
// Gated by "storage".
func StorageExists(key string) (bool, error) {
	req := struct {
		Key string `json:"key"`
	}{Key: key}

	val, err := callHost(hostStorageExists, req)
	if err != nil {
		return false, err
	}

	var out struct {
		Value bool `json:"value"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return false, &Error{Reason: ErrHostErrorCode, Message: "decode storage_exists value: " + err.Error()}
	}
	return out.Value, nil
}
