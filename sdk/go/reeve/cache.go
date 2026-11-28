//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// CacheGet retrieves the cached value for key. The bool reports presence:
// (value, true, nil) when the key exists, ("", false, nil) when it is absent.
// Gated by "cache".
func CacheGet(key string) (string, bool, error) {
	req := struct {
		Key string `json:"key"`
	}{Key: key}

	val, err := callHost(hostCacheGet, req)
	if err != nil {
		return "", false, err
	}

	var out struct {
		Value *string `json:"value"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return "", false, &Error{Reason: ErrHostErrorCode, Message: "decode cache_get value: " + err.Error()}
	}
	if out.Value == nil {
		return "", false, nil
	}
	return *out.Value, true, nil
}

// CacheSet stores value under key with an optional TTL. A ttlSeconds of 0 means
// no expiry (the host clamps to a 30-day maximum). Gated by "cache".
func CacheSet(key, value string, ttlSeconds uint64) error {
	req := struct {
		Key        string `json:"key"`
		Value      string `json:"value"`
		TTLSeconds uint64 `json:"ttlSeconds"`
	}{Key: key, Value: value, TTLSeconds: ttlSeconds}
	_, err := callHost(hostCacheSet, req)
	return err
}

// CacheRemove deletes the cached value for key. The host reports success
// regardless of whether the key previously existed. Gated by "cache".
func CacheRemove(key string) error {
	req := struct {
		Key string `json:"key"`
	}{Key: key}
	_, err := callHost(hostCacheRemove, req)
	return err
}

// CacheGetDelete atomically retrieves and removes the cached value for key. The
// bool reports presence: (value, true, nil) when the key existed, ("", false,
// nil) when it was absent. Gated by "cache".
func CacheGetDelete(key string) (string, bool, error) {
	req := struct {
		Key string `json:"key"`
	}{Key: key}

	val, err := callHost(hostCacheGetDelete, req)
	if err != nil {
		return "", false, err
	}

	var out struct {
		Value *string `json:"value"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return "", false, &Error{Reason: ErrHostErrorCode, Message: "decode cache_get_delete value: " + err.Error()}
	}
	if out.Value == nil {
		return "", false, nil
	}
	return *out.Value, true, nil
}
