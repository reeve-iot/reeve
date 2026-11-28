//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// SettingsGet reads one setting value. Returns (nil, nil) when the host
// reports the value as null or absent. Gated by "settings".
func SettingsGet(integrationKey, settingKey string) (*string, error) {
	req := struct {
		IntegrationKey string `json:"integrationKey"`
		SettingKey     string `json:"settingKey"`
	}{IntegrationKey: integrationKey, SettingKey: settingKey}

	val, err := callHost(hostSettingsGet, req)
	if err != nil {
		return nil, err
	}

	var out struct {
		Value *string `json:"value"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode settings_get value: " + err.Error()}
	}
	return out.Value, nil
}

// SettingsSet writes one setting value. Gated by "settings".
func SettingsSet(integrationKey, settingKey, value string) error {
	req := struct {
		IntegrationKey string `json:"integrationKey"`
		SettingKey     string `json:"settingKey"`
		Value          string `json:"value"`
	}{IntegrationKey: integrationKey, SettingKey: settingKey, Value: value}
	_, err := callHost(hostSettingsSet, req)
	return err
}
