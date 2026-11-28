package reeve

import "encoding/json"

const (
	ErrPermissionDeniedCode = "permission_denied"
	ErrInvalidRequestCode   = "invalid_request"
	ErrHostErrorCode        = "host_error"
	ErrNotSupportedCode     = "not_supported"
)

// It implements the error interface. The machine-readable Reason ("permission_denied",
// "invalid_request", "host_error", "not_supported") is preserved so callers can branch;
// for the common case use the IsPermissionDenied helper.
type Error struct {
	Reason string
	PermissionCode string
	Message string
}

func (e *Error) Error() string {
	if e == nil {
		return "<nil reeve.Error>"
	}
	s := e.Reason
	if s == "" {
		s = "host_error"
	}
	if e.Message != "" {
		s += ": " + e.Message
	}
	if e.PermissionCode != "" {
		s += " [" + e.PermissionCode + "]"
	}
	return s
}

//
//	if errors.Is(err, reeve.ErrPermissionDenied) { ... }
//
// To recover the gated permission code, type-assert to *reeve.Error and read
// PermissionCode (or call reeve.PermissionCode(err)).
var ErrPermissionDenied = &Error{Reason: ErrPermissionDeniedCode}

// Is supports errors.Is(err, ErrPermissionDenied): any permission_denied Error matches.
func (e *Error) Is(target error) bool {
	t, ok := target.(*Error)
	if !ok {
		return false
	}
	return t.Reason != "" && t.Reason == e.Reason &&
		t.PermissionCode == "" && t.Message == ""
}

// IsPermissionDenied reports whether err is a host permission_denied error.
func IsPermissionDenied(err error) bool {
	if e, ok := err.(*Error); ok {
		return e.Reason == ErrPermissionDeniedCode
	}
	return false
}

// PermissionCode returns the gated permission code from a permission_denied error,
// or "" when err is not a *reeve.Error or carried no code.
func PermissionCode(err error) string {
	if e, ok := err.(*Error); ok {
		return e.PermissionCode
	}
	return ""
}

type envelope struct {
	OK      bool            `json:"ok"`
	Value   json.RawMessage `json:"value"`
	ErrName string          `json:"error"`
	Code    string          `json:"code"`
	Message string          `json:"message"`
}

func parseEnvelope(respBytes []byte) (json.RawMessage, error) {
	var env envelope
	if err := json.Unmarshal(respBytes, &env); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "malformed response envelope: " + err.Error()}
	}
	if !env.OK {
		return nil, &Error{Reason: env.ErrName, PermissionCode: env.Code, Message: env.Message}
	}
	return env.Value, nil
}
