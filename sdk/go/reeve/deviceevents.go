//go:build wasip1 || wasm || tinygo.wasm

package reeve

// DeviceEmitState pushes a canonical state update for a virtual device owned
// by this plugin. stateJSON is the canonical device record named by its type, e.g.
// {"type":"Switch","channels":[{"index":1,"isOn":true}]}; without a type it is raw state.
func DeviceEmitState(deviceSourceID string, stateJSON string) error {
	req := struct {
		DeviceSourceID string `json:"deviceSourceId"`
		StateJSON      string `json:"stateJson"`
	}{DeviceSourceID: deviceSourceID, StateJSON: stateJSON}
	_, err := callHost(hostDeviceEmitState, req)
	return err
}

// DeviceEmitAvailability pushes an online/offline availability change for a
// virtual device owned by this plugin.
func DeviceEmitAvailability(deviceSourceID string, online bool) error {
	req := struct {
		DeviceSourceID string `json:"deviceSourceId"`
		Online         bool   `json:"online"`
	}{DeviceSourceID: deviceSourceID, Online: online}
	_, err := callHost(hostDeviceEmitAvailability, req)
	return err
}

// DeviceEmitRemoved notifies the host that a virtual device owned by this
// plugin has been removed and should be deprovisioned.
func DeviceEmitRemoved(deviceSourceID string) error {
	req := struct {
		DeviceSourceID string `json:"deviceSourceId"`
	}{DeviceSourceID: deviceSourceID}
	_, err := callHost(hostDeviceEmitRemoved, req)
	return err
}

// It mirrors the host DiscoveredUnmappedProperty contract (the canonical raw escape hatch
// a native driver uses for an unmapped device). ValueType is a free-form hint
// ("number"/"bool"/"string"); IsControllable declares whether the property can be commanded.
type DiscoveredProperty struct {
	Key            string   `json:"key"`
	DisplayName    string   `json:"displayName"`
	IsControllable bool     `json:"isControllable"`
	ValueType      string   `json:"valueType"`
	CurrentValue   string   `json:"currentValue,omitempty"`
	AllowedValues  []string `json:"allowedValues,omitempty"`
	Unit           string   `json:"unit,omitempty"`
	Description    string   `json:"description,omitempty"`
}

// Canonical discovered-feature contracts (mirror the host Discovered*Feature records). Build the `features`
// map for a TYPED DeviceEmitDiscovered from these; the host binds them into the selected device class.
type DiscoveredToggleFeature struct {
	StateKey       string `json:"stateKey"`
	DisplayName    string `json:"displayName"`
	IsControllable bool   `json:"isControllable"`
}
type DiscoveredNumericFeature struct {
	StateKey       string   `json:"stateKey"`
	DisplayName    string   `json:"displayName"`
	IsControllable bool     `json:"isControllable"`
	MinValue       *float64 `json:"minValue,omitempty"`
	MaxValue       *float64 `json:"maxValue,omitempty"`
	Step           *float64 `json:"step,omitempty"`
	Unit           string   `json:"unit,omitempty"`
}
type DiscoveredEnumFeature struct {
	StateKey       string   `json:"stateKey"`
	DisplayName    string   `json:"displayName"`
	IsControllable bool     `json:"isControllable"`
	AllowedValues  []string `json:"allowedValues"`
}
type DiscoveredTextFeature struct {
	StateKey       string `json:"stateKey"`
	DisplayName    string `json:"displayName"`
	IsControllable bool   `json:"isControllable"`
}
type DiscoveredColorFeature struct {
	RedKey         string `json:"redKey"`
	GreenKey       string `json:"greenKey"`
	BlueKey        string `json:"blueKey"`
	DisplayName    string `json:"displayName"`
	IsControllable bool   `json:"isControllable"`
}
type DiscoveredSwitchChannel struct {
	Index          int    `json:"index"`
	Name           string `json:"name"`
	StateKey       string `json:"stateKey"`
	IsControllable bool   `json:"isControllable"`
}

// A subsequent DeviceEmitState for an unregistered source is a no-op, so a driver must call this first. A
// blank friendlyName falls back to sourceID. For a genuinely unmapped device use DeviceEmitUnknown.
func DeviceEmitDiscovered(deviceKind, sourceID, friendlyName, sourceTopic string, features map[string]any) error {
	req := map[string]any{"deviceKind": deviceKind, "sourceId": sourceID}
	if friendlyName != "" {
		req["friendlyName"] = friendlyName
	}
	if sourceTopic != "" {
		req["sourceTopic"] = sourceTopic
	}
	for k, v := range features {
		req[k] = v
	}
	_, err := callHost(hostDeviceEmitDiscovered, req)
	return err
}

// registers a DiscoveredUnknownDevice carrying the supplied properties. Prefer DeviceEmitDiscovered with a
// real deviceKind whenever the device fits a canonical class. Baseline; blank friendlyName falls back to sourceID.
func DeviceEmitUnknown(sourceID, friendlyName, sourceTopic string, properties []DiscoveredProperty) error {
	req := struct {
		DeviceKind     string               `json:"deviceKind"`
		SourceID       string               `json:"sourceId"`
		FriendlyName   string               `json:"friendlyName,omitempty"`
		SourceTopic    string               `json:"sourceTopic,omitempty"`
		Unmapped       []DiscoveredProperty `json:"unmappedProperties,omitempty"`
	}{DeviceKind: "unknown", SourceID: sourceID, FriendlyName: friendlyName, SourceTopic: sourceTopic, Unmapped: properties}
	_, err := callHost(hostDeviceEmitDiscovered, req)
	return err
}
