//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// ScenesList returns all scenes accessible to this plugin, each as a raw
// SceneSummary JSON document. Gated by "scenes.control".
func ScenesList() ([]json.RawMessage, error) {
	val, err := callHost(hostScenesList, struct{}{})
	if err != nil {
		return nil, err
	}
	var scenes []json.RawMessage
	if err := json.Unmarshal(val, &scenes); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode scenes_list value: " + err.Error()}
	}
	return scenes, nil
}

// ScenesActivate triggers the scene identified by sceneID.
// Gated by "scenes.control".
func ScenesActivate(sceneID string) error {
	req := struct {
		SceneID string `json:"sceneId"`
	}{SceneID: sceneID}
	_, err := callHost(hostScenesActivate, req)
	return err
}
