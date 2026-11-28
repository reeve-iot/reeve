//go:build wasip1 || wasm || tinygo.wasm

package reeve

import "encoding/json"

// OAuthClientTokenSet is the host-managed OAuth client token set.
// The host is the schema authority; ExpiresAt is an RFC3339 timestamp.
type OAuthClientTokenSet struct {
	AccessToken string `json:"accessToken"`
	RefreshToken *string `json:"refreshToken"`
	ExpiresAt string `json:"expiresAt"`
	ScopeSpaceSeparated string `json:"scopeSpaceSeparated"`
}

// OAuthClientGetToken returns the current OAuth client token set for
// pluginInstanceID, or (nil, nil) when no token is stored (not yet authorised
// or revoked). Gated by "oauth.client".
func OAuthClientGetToken(pluginInstanceID string) (*OAuthClientTokenSet, error) {
	req := struct {
		PluginInstanceID string `json:"pluginInstanceId"`
	}{PluginInstanceID: pluginInstanceID}

	val, err := callHost(hostOAuthClientGetToken, req)
	if err != nil {
		return nil, err
	}
	if len(val) == 0 || string(val) == "null" {
		return nil, nil
	}
	var ts OAuthClientTokenSet
	if err := json.Unmarshal(val, &ts); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode oauth_client_get_token value: " + err.Error()}
	}
	return &ts, nil
}
