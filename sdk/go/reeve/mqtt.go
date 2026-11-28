//go:build wasip1 || wasm || tinygo.wasm

package reeve

// It returns nil when the host accepted the publish; a non-nil error (e.g.
// permission_denied when "mqtt.outbound" is not granted, or invalid_request when
// the instance configuration names no broker in Host). Gated by "mqtt.outbound".
func MqttPublish(topic, payload string, qos uint8, retain bool) error {
	req := struct {
		Topic   string `json:"topic"`
		Payload string `json:"payload"`
		QoS     uint8  `json:"qos"`
		Retain  bool   `json:"retain"`
	}{Topic: topic, Payload: payload, QoS: qos, Retain: retain}
	_, err := callHost(hostMqttPublish, req)
	return err
}
