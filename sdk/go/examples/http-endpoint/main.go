//	handle_request (export): input  = { method, path, query?, headers:{}, body? }
//	                         output = { status, headers:{}, body? }
//
// Build (TinyGo, WASI):
//
//	tinygo build -o http-endpoint.wasm -target=wasip1 -buildmode=c-shared -no-debug .
package main

import (
	"encoding/json"

	"github.com/reeve-iot/reeve/sdk/go/reeve"
)

func descriptor() *reeve.PluginDescriptor {
	return reeve.NewDescriptor(reeve.KindHTTPEndpoint, "Path Echo Endpoint (Go)").
		WithDescription("Echoes the inbound request path (Go/TinyGo WASM).").
		WithCategory("endpoint").
		WithRequestedPermissions("http.endpoints")
}

//go:wasmexport describe
func describe() int32 {
	return reeve.Describe(descriptor())
}

//go:wasmexport handle_request
func handle_request() int32 {
	return reeve.HandleRequest(func(req reeve.EndpointRequest) (reeve.EndpointResponse, error) {
		body, err := json.Marshal(map[string]string{
			"method": req.Method,
			"path":   req.Path,
		})
		if err != nil {
			return reeve.EndpointResponse{}, err
		}
		return reeve.EndpointResponse{
			Status: 200,
			Headers: map[string]string{
				"content-type": "application/json",
				"x-echo-path":  req.Path,
			},
			Body: string(body),
		}, nil
	})
}

func main() {}
