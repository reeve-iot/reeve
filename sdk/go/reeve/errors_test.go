package reeve

import (
	"errors"
	"testing"
)

func TestParseEnvelope_OK(t *testing.T) {
	val, err := parseEnvelope([]byte(`{"ok":true,"value":{"status":200}}`))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if string(val) != `{"status":200}` {
		t.Fatalf("unexpected value: %s", val)
	}
}

func TestParseEnvelope_OKNullValue(t *testing.T) {
	val, err := parseEnvelope([]byte(`{"ok":true,"value":null}`))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if string(val) != "null" {
		t.Fatalf("expected null value, got: %s", val)
	}
}

func TestParseEnvelope_PermissionDenied(t *testing.T) {
	_, err := parseEnvelope([]byte(
		`{"ok":false,"error":"permission_denied","code":"http.outbound","message":"nope"}`))
	if err == nil {
		t.Fatal("expected an error")
	}
	if !IsPermissionDenied(err) {
		t.Fatalf("IsPermissionDenied = false, want true (%v)", err)
	}
	if !errors.Is(err, ErrPermissionDenied) {
		t.Fatalf("errors.Is(err, ErrPermissionDenied) = false, want true (%v)", err)
	}
	if got := PermissionCode(err); got != "http.outbound" {
		t.Fatalf("PermissionCode = %q, want http.outbound", got)
	}
}

func TestParseEnvelope_OtherErrorsAreNotPermissionDenied(t *testing.T) {
	for _, reason := range []string{ErrInvalidRequestCode, ErrHostErrorCode, ErrNotSupportedCode} {
		_, err := parseEnvelope([]byte(`{"ok":false,"error":"` + reason + `","message":"x"}`))
		if err == nil {
			t.Fatalf("%s: expected error", reason)
		}
		if IsPermissionDenied(err) {
			t.Fatalf("%s: IsPermissionDenied = true, want false", reason)
		}
		if errors.Is(err, ErrPermissionDenied) {
			t.Fatalf("%s: errors.Is(ErrPermissionDenied) = true, want false", reason)
		}
	}
}

func TestParseEnvelope_Malformed(t *testing.T) {
	_, err := parseEnvelope([]byte(`not json`))
	if err == nil {
		t.Fatal("expected error on malformed envelope")
	}
	var re *Error
	if !errors.As(err, &re) || re.Reason != ErrHostErrorCode {
		t.Fatalf("want host_error, got %v", err)
	}
}

func TestErrorString(t *testing.T) {
	e := &Error{Reason: ErrPermissionDeniedCode, PermissionCode: "devices.control", Message: "denied"}
	if got := e.Error(); got != "permission_denied: denied [devices.control]" {
		t.Fatalf("unexpected Error() = %q", got)
	}
}

func TestNewDescriptorDefaults(t *testing.T) {
	d := NewDescriptor(KindNotificationSink, "X")
	if d.SchemaVersion != AbiVersion {
		t.Fatalf("SchemaVersion = %q, want %q", d.SchemaVersion, AbiVersion)
	}
	if d.WorkflowBlocks == nil {
		t.Fatal("WorkflowBlocks must be non-nil for the wire schema")
	}
}
