// The committed e2e fixture (backend/tests/Fixtures/wasm/peer-service.wasm) is built from
// the Rust reference; this Go module is the language-parity example. Its reply shape matches
// the Rust one so either can back WasmPeerCallE2ETests.
package main

import (
	"encoding/json"

	"github.com/reeve-iot/reeve/sdk/go/reeve"
)

func descriptor() *reeve.PluginDescriptor {
	return reeve.NewDescriptor(reeve.KindNotificationSink, "Peer Service (Go)").
		WithDescription("Notification sink that also answers peer calls (peer-RPC producer example).").
		WithCategory("notification").
		ExposePeerCall()
}

//go:wasmexport describe
func describe() int32 {
	return reeve.Describe(descriptor())
}

//go:wasmexport send
func send() int32 {
	return reeve.HandleSend(func(reeve.NotificationInput) error { return nil })
}

//go:wasmexport test
func test() int32 {
	return reeve.HandleTest(func() []reeve.ChannelTestResult {
		return []reeve.ChannelTestResult{{ChannelName: "peer-service", Success: true}}
	})
}

//go:wasmexport handle_peer_call
func handle_peer_call() int32 {
	return reeve.HandlePeerCall(func(callerPluginTypeID, payload string) (string, error) {
		reply, err := json.Marshal(map[string]string{
			"from":     "peer-service",
			"calledBy": callerPluginTypeID,
			"echo":     payload,
		})
		if err != nil {
			return "", err
		}
		return string(reply), nil
	})
}

func main() {}
