//go:build wasip1 || wasm || tinygo.wasm

package reeve

import (
	"encoding/base64"
	"encoding/json"

	"github.com/extism/go-pdk"
)

// LogLevel follows the host (.NET LogLevel) ordinal.
type LogLevel uint64

const (
	LogTrace       LogLevel = 0
	LogDebug       LogLevel = 1
	LogInformation LogLevel = 2
	LogWarning     LogLevel = 3
	LogError       LogLevel = 4
	LogCritical    LogLevel = 5
)

// Log emits a structured log record at level. Fire-and-forget: the host import
// returns nothing and Log cannot fail.
func Log(level LogLevel, message string) {
	mem := pdk.AllocateString(message)
	hostLog(uint64(level), mem.Offset())
	mem.Free()
}

// Convenience level helpers.
func LogTracef(message string) { Log(LogTrace, message) }
func LogDebugf(message string) { Log(LogDebug, message) }
func LogInfo(message string)   { Log(LogInformation, message) }
func LogWarn(message string)   { Log(LogWarning, message) }
func LogErr(message string)    { Log(LogError, message) }

// SecretProtect protects raw bytes under this instance's host-side purpose and
// returns the protected bytes. Keying material never crosses into the guest; the
// base64 wire framing is handled internally.
func SecretProtect(data []byte) ([]byte, error) {
	req := struct {
		DataB64 string `json:"dataB64"`
	}{DataB64: base64.StdEncoding.EncodeToString(data)}

	val, err := callHost(hostSecretProtect, req)
	if err != nil {
		return nil, err
	}
	var out struct {
		ProtectedB64 string `json:"protectedB64"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode secret_protect value: " + err.Error()}
	}
	return base64.StdEncoding.DecodeString(out.ProtectedB64)
}

// SecretUnprotect reverses SecretProtect, returning the original raw bytes.
func SecretUnprotect(protected []byte) ([]byte, error) {
	req := struct {
		ProtectedB64 string `json:"protectedB64"`
	}{ProtectedB64: base64.StdEncoding.EncodeToString(protected)}

	val, err := callHost(hostSecretUnprotect, req)
	if err != nil {
		return nil, err
	}
	var out struct {
		DataB64 string `json:"dataB64"`
	}
	if err := json.Unmarshal(val, &out); err != nil {
		return nil, &Error{Reason: ErrHostErrorCode, Message: "decode secret_unprotect value: " + err.Error()}
	}
	return base64.StdEncoding.DecodeString(out.DataB64)
}

// AuditEntry is one structured audit record. Actor is fixed host-side to this
// plugin instance. Metadata, when non-nil, is marshaled as the JSON "metadata" object.
type AuditEntry struct {
	Action     string         `json:"action"`
	EntityType string         `json:"entityType"`
	EntityID   string         `json:"entityId,omitempty"`
	Metadata   map[string]any `json:"metadata,omitempty"`
}

// AuditWrite appends a structured audit record.
func AuditWrite(e AuditEntry) error {
	_, err := callHost(hostAuditWrite, e)
	return err
}

// Issue is an operational repair issue raised by this plugin.
type Issue struct {
	Code         string         `json:"code"`
	Severity     string         `json:"severity"`
	Message      string         `json:"message"`
	FixHint      string         `json:"fixHint,omitempty"`
	RepairFlowID string         `json:"repairFlowId,omitempty"`
	Metadata     map[string]any `json:"metadata,omitempty"`
}

// IssueRaise raises (or updates) an operational repair issue for this plugin.
func IssueRaise(i Issue) error {
	_, err := callHost(hostIssueRaise, i)
	return err
}

// IssueClear clears a previously-raised issue by its code.
func IssueClear(code string) error {
	req := struct {
		Code string `json:"code"`
	}{Code: code}
	_, err := callHost(hostIssueClear, req)
	return err
}
