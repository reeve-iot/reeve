package main

import (
	"strings"

	"github.com/reeve-iot/reeve/sdk/go/reeve"
)

const sourceID = "endpoint-switch-1"

func descriptor() *reeve.PluginDescriptor {
	return reeve.NewDescriptor(reeve.KindHTTPEndpoint, "Switch Endpoint (Go)").
		WithDescription("Reports an on/off switch posted to its endpoint as a canonical device (Go/TinyGo WASM).").
		WithCategory("endpoint").
		WithRequestedPermissions("http.endpoints")
}

func announce() error {
	return reeve.DeviceEmitDiscovered("switch", sourceID, "Endpoint Switch 1", "", map[string]any{
		"channels": []reeve.DiscoveredSwitchChannel{
			{Index: 1, Name: "Switch", StateKey: "state", IsControllable: false},
		},
	})
}

//go:wasmexport describe
func describe() int32 { return reeve.Describe(descriptor()) }

//go:wasmexport handle_request
func handle_request() int32 {
	return reeve.HandleRequest(func(req reeve.EndpointRequest) (reeve.EndpointResponse, error) {
		if !strings.EqualFold(req.Method, "POST") || strings.Trim(req.Path, "/") != "switch" {
			return reeve.EndpointResponse{Status: 404}, nil
		}
		state := ""
		switch strings.ToUpper(strings.TrimSpace(req.Body)) {
		case "ON":
			state = `{"type":"Switch","channels":[{"index":1,"isOn":true}]}`
		case "OFF":
			state = `{"type":"Switch","channels":[{"index":1,"isOn":false}]}`
		default:
			return reeve.EndpointResponse{Status: 400}, nil
		}
		if err := announce(); err != nil {
			return reeve.EndpointResponse{}, err
		}
		if err := reeve.DeviceEmitState(sourceID, state); err != nil {
			return reeve.EndpointResponse{}, err
		}
		if err := reeve.DeviceEmitAvailability(sourceID, true); err != nil {
			return reeve.EndpointResponse{}, err
		}
		return reeve.EndpointResponse{Status: 204}, nil
	})
}

func main() {}
