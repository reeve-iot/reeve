using System.Text.Json;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed record GatewaySettingsRow(
    string? DockerGatewayUrl,
    string? KubernetesGatewayUrl,
    string? KubernetesNamespace,
    string? ManualExternalGatewayUrl)
{
    public static readonly GatewaySettingsRow Empty = new(null, null, null, null);

    public static GatewaySettingsRow From(JsonElement raw) => new(
        GatewaySettingsKeys.Value(raw, GatewaySettingsKeys.DockerGatewayUrl),
        GatewaySettingsKeys.Value(raw, GatewaySettingsKeys.KubernetesGatewayUrl),
        GatewaySettingsKeys.Value(raw, GatewaySettingsKeys.KubernetesNamespace),
        GatewaySettingsKeys.Value(raw, GatewaySettingsKeys.ManualExternalGatewayUrl));

    public string? Url(GatewaySettingsKey key) =>
        key == GatewaySettingsKeys.DockerGatewayUrl ? DockerGatewayUrl
        : key == GatewaySettingsKeys.KubernetesGatewayUrl ? KubernetesGatewayUrl
        : key == GatewaySettingsKeys.ManualExternalGatewayUrl ? ManualExternalGatewayUrl
        : null;
}
