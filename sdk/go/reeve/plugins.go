//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// PluginsGetPeers returns all peer plugin instances accessible to this plugin,
// each as a raw PeerPluginRef JSON document ({instanceId, pluginTypeId}).
// Gated by "plugins.invoke".
func PluginsGetPeers() ([]json.RawMessage, error) {
	val, err := callHost(hostPluginsGetPeers, struct{}{})
	if err != nil {
		return nil, err
	}
	var peers []json.RawMessage
	if err := json.Unmarshal(val, &peers); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode plugins_get_peers value: " + err.Error()}
	}
	return peers, nil
}

// instance id (from PluginsGetPeers) to disambiguate when more than one instance of the type runs.
//
// Host errors: "not_supported" when no peer-callable instance of the type runs; "invalid_request" when the
// type has more than one instance and instanceID was empty.
func PluginsInvoke(pluginTypeID, payload, instanceID string) (string, error) {
	req := struct {
		PluginTypeID string `json:"pluginTypeId"`
		Payload      string `json:"payload"`
		InstanceID   string `json:"instanceId,omitempty"`
	}{PluginTypeID: pluginTypeID, Payload: payload, InstanceID: instanceID}

	val, err := callHost(hostPluginsInvoke, req)
	if err != nil {
		return "", err
	}
	var reply string
	if err := json.Unmarshal(val, &reply); err != nil {
		return "", &Error{Reason: ErrHostErrorCode, Message: "decode plugins_invoke reply: " + err.Error()}
	}
	return reply, nil
}
