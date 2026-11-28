//	execute  (export): input  = { "deviceSourceId","deviceType","values":[…] } (canonical)
//	                   output = "{}" (command translated + published via mqtt_publish)
//
// Build (TinyGo, WASI):
//
//	tinygo build -o mqtt-device-driver.wasm -target=wasip1 -buildmode=c-shared -no-debug .
package main

import (
	"strings"

	"github.com/reeve-iot/reeve/sdk/go/reeve"
)

const (
	sourceID     = "mqtt-switch-1"
	stateTopic   = "home/switch1"
	commandTopic = "home/switch1/set"
	channelKey = "switch.channels[1].isOn"
)

func descriptor() *reeve.PluginDescriptor {
	return reeve.NewDescriptor(reeve.KindDeviceDriver, "MQTT Switch Driver (Go)").
		WithDescription("Bridges a single on/off MQTT switch as a canonical device (Go/TinyGo WASM).").
		WithCategory("device-driver").
		WithConfigSchema(
			reeve.ConfigField{Name: "Topics", Label: "Subscribe topics", Type: "text", Required: true,
				Description: "Comma-separated state topics, e.g. home/switch1"},
			reeve.ConfigField{Name: "Host", Label: "Broker host", Type: "text", Required: true},
		).
		WithRequestedPermissions("mqtt.outbound")
}

func announce() error {
	return reeve.DeviceEmitDiscovered("switch", sourceID, "MQTT Switch 1", stateTopic, map[string]any{
		"channels": []reeve.DiscoveredSwitchChannel{
			{Index: 1, Name: "Switch", StateKey: "state", IsControllable: true},
		},
	})
}

//go:wasmexport describe
func describe() int32 { return reeve.Describe(descriptor()) }

//go:wasmexport on_event
func onEvent() int32 {
	return reeve.HandleOnEvent(func(ev reeve.DeviceEvent) (reeve.FireDecision, error) {
		switch {
		case ev.IsResync():
			return reeve.FireDecision{}, announce()
		case ev.IsMQTT():
			if err := announce(); err != nil {
				return reeve.FireDecision{}, err
			}
			isOn := false
			switch strings.ToUpper(strings.TrimSpace(ev.Payload)) {
			case "ON", "1", "TRUE":
				isOn = true
			}
			state := `{"type":"Switch","channels":[{"index":1,"isOn":false}]}`
			if isOn {
				state = `{"type":"Switch","channels":[{"index":1,"isOn":true}]}`
			}
			if err := reeve.DeviceEmitState(sourceID, state); err != nil {
				return reeve.FireDecision{}, err
			}
			return reeve.FireDecision{}, reeve.DeviceEmitAvailability(sourceID, true)
		}
		return reeve.FireDecision{}, nil
	})
}

//go:wasmexport execute
func execute() int32 {
	return reeve.HandleExecuteCommand(func(cmd reeve.DriverCommand) error {
		for _, v := range cmd.Values {
			if v.Key == channelKey && v.Kind == "Toggle" {
				wire := "OFF"
				if v.BoolValue != nil && *v.BoolValue {
					wire = "ON"
				}
				if err := reeve.MqttPublish(commandTopic, wire, 1, false); err != nil {
					return err
				}
			}
		}
		return nil
	})
}

func main() {}
