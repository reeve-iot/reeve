using MQTTnet;

namespace Reeve.Infrastructure.Plugins.Mqtt;

internal sealed class MqttConnectRefusedException(MqttClientConnectResultCode resultCode, string? reason)
    : Exception($"Broker returned {resultCode}: {reason}");
