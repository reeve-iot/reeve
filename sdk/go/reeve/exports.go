//go:build wasip1 || wasm || tinygo.wasm

package reeve

import (
	"encoding/json"

	"github.com/extism/go-pdk"
)

// Input returns the raw plugin input buffer bytes.
func Input() []byte { return pdk.Input() }

// InputString returns the plugin input buffer as a string.
func InputString() string { return pdk.InputString() }

// Output writes raw bytes to the plugin output buffer.
func Output(b []byte) { pdk.Output(b) }

// OutputString writes a string to the plugin output buffer.
func OutputString(s string) { pdk.OutputString(s) }

// OutputJSON marshals v and writes it to the output buffer. A marshal failure is
// reported via SetError and returns a non-zero code (suitable as an export return).
func OutputJSON(v any) int32 {
	b, err := json.Marshal(v)
	if err != nil {
		return SetError("marshal output: " + err.Error())
	}
	pdk.Output(b)
	return 0
}

// InputJSON unmarshals the plugin input buffer into v.
func InputJSON(v any) error {
	return json.Unmarshal(pdk.Input(), v)
}

// SetError records a guest-side failure message on the Extism error channel and
// returns 1 so it can be used directly as an export's non-zero return:
//
//	return reeve.SetError("boom")
func SetError(message string) int32 {
	pdk.SetError(messageError(message))
	return 1
}

type messageError string

func (m messageError) Error() string { return string(m) }

// Describe writes the descriptor to the output buffer as JSON. Use it as the body
// of the exported describe():
//
//	//go:wasmexport describe
//	func describe() int32 { return reeve.Describe(buildDescriptor()) }
func Describe(d *PluginDescriptor) int32 {
	return OutputJSON(d)
}

// NotificationInput is the decoded send() input payload.
type NotificationInput struct {
	Title   string `json:"title"`
	Message string `json:"message"`
	Level   string `json:"level,omitempty"`
	UserID  string `json:"userId,omitempty"`
}

// HandleSend decodes the send() input, invokes fn, and on error calls SetError.
// Returns 0 on success, 1 on failure — use it as the body of the exported send().
func HandleSend(fn func(NotificationInput) error) int32 {
	var in NotificationInput
	if err := InputJSON(&in); err != nil {
		return SetError("invalid send input: " + err.Error())
	}
	if err := fn(in); err != nil {
		return SetError(err.Error())
	}
	return 0
}

// ChannelTestResult is one entry of the test() output array.
type ChannelTestResult struct {
	ChannelName  string `json:"channelName"`
	Success      bool   `json:"success"`
	ErrorMessage string `json:"errorMessage,omitempty"`
}

// HandleTest invokes fn and writes its results array to the output buffer as JSON.
// Use it as the body of the exported test().
func HandleTest(fn func() []ChannelTestResult) int32 {
	results := fn()
	if results == nil {
		results = []ChannelTestResult{}
	}
	return OutputJSON(results)
}

// EndpointRequest is the decoded handle_request() input. Path is the segment
// BELOW the host prefix (api/plugins/{pluginTypeId}/...); Query is the raw query
// string (no leading '?').
type EndpointRequest struct {
	Method  string            `json:"method"`
	Path    string            `json:"path"`
	Query   string            `json:"query,omitempty"`
	Headers map[string]string `json:"headers,omitempty"`
	Body    string            `json:"body,omitempty"`
}

// EndpointResponse is the handle_request() output the host writes back.
type EndpointResponse struct {
	Status  int               `json:"status"`
	Headers map[string]string `json:"headers,omitempty"`
	Body    string            `json:"body,omitempty"`
}

// HandleRequest decodes the handle_request() input, invokes fn, and writes its
// EndpointResponse to the output buffer as JSON. On a decode/handler error it calls
// SetError. Use it as the body of the exported handle_request().
func HandleRequest(fn func(EndpointRequest) (EndpointResponse, error)) int32 {
	var req EndpointRequest
	if err := InputJSON(&req); err != nil {
		return SetError("invalid handle_request input: " + err.Error())
	}
	resp, err := fn(req)
	if err != nil {
		return SetError(err.Error())
	}
	if resp.Status == 0 {
		resp.Status = 200
	}
	return OutputJSON(resp)
}

// the returned reply string to the output buffer. On a decode/handler error it calls SetError. Use it as the
// body of the exported handle_peer_call() — the peer-RPC producer side (gated by the CALLER's
// "plugins.invoke"). payload and the reply are an opaque contract between the two plugins.
func HandlePeerCall(fn func(callerPluginTypeID, payload string) (string, error)) int32 {
	var in struct {
		CallerPluginTypeID string `json:"callerPluginTypeId"`
		CallerInstanceID   string `json:"callerInstanceId"`
		Payload            string `json:"payload"`
	}
	if err := InputJSON(&in); err != nil {
		return SetError("invalid handle_peer_call input: " + err.Error())
	}
	reply, err := fn(in.CallerPluginTypeID, in.Payload)
	if err != nil {
		return SetError(err.Error())
	}
	OutputString(reply)
	return 0
}

// BlockExecution is the decoded execute() input for the workflow-block world:
//
//	{ "blockTypeId": "...", "inputs": { "port": <value>, ... } }
type BlockExecution struct {
	BlockTypeID string                     `json:"blockTypeId"`
	Inputs      map[string]json.RawMessage `json:"inputs"`
}

// HandleExecute decodes the execute() input, invokes fn, and writes
// { "outputs": { "port": <value>, ... } } to the output buffer. On error it calls
// SetError. Use it as the body of the exported execute().
func HandleExecute(fn func(BlockExecution) (map[string]any, error)) int32 {
	var ex BlockExecution
	if err := InputJSON(&ex); err != nil {
		return SetError("invalid execute input: " + err.Error())
	}
	outputs, err := fn(ex)
	if err != nil {
		return SetError(err.Error())
	}
	if outputs == nil {
		outputs = map[string]any{}
	}
	return OutputJSON(struct {
		Outputs map[string]any `json:"outputs"`
	}{Outputs: outputs})
}

// serialises one pushed event under a "type" discriminator: "mqtt" (mqtt-subscriber /
// device-driver — carries Topic+Payload), "resync" (device-driver — carries neither),
// or "device-state" (trigger — carries Snapshot, the canonical device JSON).
type DeviceEvent struct {
	Type     string          `json:"type"`
	Topic    string          `json:"topic,omitempty"`
	Payload  string          `json:"payload,omitempty"`
	Snapshot json.RawMessage `json:"snapshot,omitempty"`
}

// IsMQTT reports an inbound MQTT message event.
func (e DeviceEvent) IsMQTT() bool { return e.Type == "mqtt" }

// IsResync reports a resync request (device-driver should re-announce its devices).
func (e DeviceEvent) IsResync() bool { return e.Type == "resync" }

// IsDeviceState reports a trigger device-state push (read Snapshot for the device JSON).
func (e DeviceEvent) IsDeviceState() bool { return e.Type == "device-state" }

// FireDecision is the trigger on_event() output: { "fire": bool }. Any other shape is
// treated by the host as no-fire.
type FireDecision struct {
	Fire bool `json:"fire"`
}

// to the output buffer as JSON. For mqtt-subscriber/device-driver guests (which emit via
// DeviceEmit* and have no fire-decision), return FireDecision{} — the host ignores it.
// Use it as the body of the exported on_event().
func HandleOnEvent(fn func(DeviceEvent) (FireDecision, error)) int32 {
	var ev DeviceEvent
	if err := InputJSON(&ev); err != nil {
		return SetError("invalid on_event input: " + err.Error())
	}
	decision, err := fn(ev)
	if err != nil {
		return SetError(err.Error())
	}
	return OutputJSON(decision)
}

// Mirrors the host DeviceCommandValue: a capability Key, a Kind discriminator
// (PascalCase, e.g. "Toggle"/"Enum"/"Number"/"Text"/"OpenEnum"/"Color") and exactly one
// populated value member. Read the member matching Kind.
type DriverCommandValue struct {
	Key         string          `json:"key"`
	Kind        string          `json:"kind"`
	BoolValue   *bool           `json:"boolValue,omitempty"`
	TokenValue  *string         `json:"tokenValue,omitempty"`
	NumberValue *float64        `json:"numberValue,omitempty"`
	TextValue   *string         `json:"textValue,omitempty"`
	ColorValue  json.RawMessage `json:"colorValue,omitempty"`
}

// DriverCommand is the decoded execute() input for the device-driver world: the
// canonical CanonicalDeviceCommandRequest wire shape plus the target source id. The
// guest translates each value to its vendor wire form (e.g. via MqttPublish).
type DriverCommand struct {
	DeviceSourceID string               `json:"deviceSourceId"`
	DeviceType     string               `json:"deviceType"`
	Values         []DriverCommandValue `json:"values"`
}

// HandleExecuteCommand decodes the device-driver execute() input, invokes fn, and on
// error calls SetError. On success it writes "{}" (the host ignores the body). Use it as
// the body of the exported execute() for a device-driver plugin.
func HandleExecuteCommand(fn func(DriverCommand) error) int32 {
	var cmd DriverCommand
	if err := InputJSON(&cmd); err != nil {
		return SetError("invalid execute input: " + err.Error())
	}
	if err := fn(cmd); err != nil {
		return SetError(err.Error())
	}
	OutputString("{}")
	return 0
}
