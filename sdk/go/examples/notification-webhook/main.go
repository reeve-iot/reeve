//	send     (export): input  = { title, message, level?, userId? }; ok=0 / fail=error-set + 1
//	test     (export): output = [ { channelName, success, errorMessage? } ]
//
// Build (TinyGo, WASI):
//
//	tinygo build -o notification-webhook.wasm -target=wasip1 -buildmode=c-shared -no-debug .
package main

import (
	"github.com/reeve-iot/reeve/sdk/go/reeve"
)

const webhookURL = "https://hooks.reeve.test/notify"

func descriptor() *reeve.PluginDescriptor {
	return reeve.NewDescriptor(reeve.KindNotificationSink, "HTTP Webhook Notifier (Go)").
		WithDescription("Delivers notifications to an HTTP webhook (Go/TinyGo WASM).").
		WithCategory("notification").
		WithConfigSchema(reeve.ConfigField{
			Name:     "url",
			Label:    "Webhook URL",
			Type:     "text",
			Required: true,
		}).
		WithRequestedPermissions("http.outbound")
}

func postNotification(body []byte) error {
	_, err := reeve.HTTPFetch(reeve.HTTPRequest{
		Method:  "POST",
		URL:     webhookURL,
		Headers: map[string]string{"content-type": "application/json"},
		Body:    body,
	})
	return err
}

//go:wasmexport describe
func describe() int32 {
	return reeve.Describe(descriptor())
}

//go:wasmexport send
func send() int32 {
	return reeve.HandleSend(func(in reeve.NotificationInput) error {
		body, err := marshalNotification(in.Title, in.Message)
		if err != nil {
			return err
		}
		return postNotification(body)
	})
}

//go:wasmexport test
func test() int32 {
	return reeve.HandleTest(func() []reeve.ChannelTestResult {
		body, _ := marshalNotification("test", "test")
		if err := postNotification(body); err != nil {
			return []reeve.ChannelTestResult{{
				ChannelName:  "http",
				Success:      false,
				ErrorMessage: err.Error(),
			}}
		}
		return []reeve.ChannelTestResult{{ChannelName: "http", Success: true}}
	})
}

func main() {}
