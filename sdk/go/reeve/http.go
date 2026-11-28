//go:build wasip1 || wasm || tinygo.wasm

package reeve

import (
	"encoding/base64"
	"encoding/json"
)

// HTTPRequest is a typed outbound HTTP request. The body is carried as raw bytes;
// the SDK handles the base64 wire framing internally. Headers is a flat name->value
// map (mirroring the host request JSON). Gated by the "http.outbound" permission.
type HTTPRequest struct {
	Method  string
	URL     string
	Headers map[string]string
	Body    []byte
	TimeoutMs uint32
}

// HTTPResponse is a typed outbound HTTP response. Body is the decoded raw bytes.
type HTTPResponse struct {
	Status  int
	Headers map[string]string
	Body    []byte
}

type httpRequestWire struct {
	Method    string            `json:"method"`
	URL       string            `json:"url"`
	Headers   map[string]string `json:"headers,omitempty"`
	BodyB64   string            `json:"bodyB64,omitempty"`
	TimeoutMs *uint32           `json:"timeoutMs,omitempty"`
}

type httpResponseWire struct {
	Status  int               `json:"status"`
	Headers map[string]string `json:"headers"`
	BodyB64 string            `json:"bodyB64"`
}

// the host SSRF guard. When the "http.outbound" permission is not granted the host
// returns a permission_denied envelope, surfaced here as an error for which
// reeve.IsPermissionDenied reports true.
func HTTPFetch(req HTTPRequest) (*HTTPResponse, error) {
	wire := httpRequestWire{
		Method:  req.Method,
		URL:     req.URL,
		Headers: req.Headers,
	}
	if len(req.Body) > 0 {
		wire.BodyB64 = base64.StdEncoding.EncodeToString(req.Body)
	}
	if req.TimeoutMs > 0 {
		t := req.TimeoutMs
		wire.TimeoutMs = &t
	}

	val, err := callHost(hostHTTPFetch, wire)
	if err != nil {
		return nil, err
	}

	var rw httpResponseWire
	if err := json.Unmarshal(val, &rw); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode http_fetch value: " + err.Error()}
	}
	body, err := base64.StdEncoding.DecodeString(rw.BodyB64)
	if err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode response body: " + err.Error()}
	}
	return &HTTPResponse{Status: rw.Status, Headers: rw.Headers, Body: body}, nil
}
