using System.Text.Json;

namespace Reeve.Tests.Shared;

internal static class GatewaySettingsRowData
{
    public static readonly string[] Rows =
    [
        "null",
        "{}",
        """{"providers":{}}""",
        """{"providers":{"docker":{"gatewayUrl":"  ws://docker-override:1234  "}}}""",
        """{"providers":{"docker":{"gatewayUrl":" "},"manual":{"externalGatewayUrl":" wss://ext.example "}}}""",
        """{"providers":{"docker":{"gatewayUrl":"ws://docker"},"manual":{"externalGatewayUrl":"wss://ext.example"}}}""",
        KubernetesUrlOverrideRow,
        """{"providers":{"kubernetes":{"gatewayUrl":"  ws://k8s-padded  ","namespace":"home"}}}""",
        """{"providers":{"kubernetes":{"gatewayUrl":"   ","namespace":"home"}}}""",
        """{"providers":{"kubernetes":{"gatewayUrl":"","namespace":"home"}}}""",
        """{"providers":{"kubernetes":{"namespace":"  "}}}""",
        """{"providers":{"manual":{"externalGatewayUrl":"   "}}}""",
        """{"providers":{"manual":null}}""",
        """{"providers":{"kubernetes":{"namespace":"  padded  "}}}""",
        """{"providers":{"Docker":{"gatewayUrl":"ws://mixed-case"}}}""",
        """{"providers":{"Kubernetes":null}}""",
        """{"providers":{"docker":{"gatewayUrl":"ws://first"},"DOCKER":{"gatewayUrl":"ws://last"}}}""",
    ];

    public static readonly string[] OptionSets =
    [
        "",
        "BackendServiceName=reeve;DefaultNamespace=home",
        "BackendServicePort=8443;BackendPort=9090",
        "BackendNamespace=backend-ns",
        "BackendNamespace= ",
        "BackendNamespace=  padded-backend  ",
    ];

    public const string PaddedManualUrl = "  wss://GW.Example:443/base/  ";

    public const string KubernetesUrlOverrideRow = """{"providers":{"kubernetes":{"gatewayUrl":"ws://k8s-override"}}}""";

    public const string DockerRow = """{"provider":"docker"}""";

    public const string DockerUrlOverrideRow =
        """{"provider":"docker","providers":{"docker":{"gatewayUrl":"  ws://docker-override:1234  "}}}""";

    public static readonly string DockerManualUrlRow =
        $$"""{"provider":"docker","providers":{"manual":{"externalGatewayUrl":"{{PaddedManualUrl}}"} } }""";

    public const string KubernetesRow = """{"provider":"kubernetes"}""";

    public const string KubernetesNamespaceRow =
        """{"provider":"kubernetes","providers":{"kubernetes":{"namespace":"home"}}}""";

    public const string ManualRow = """{"provider":"manual"}""";

    public static readonly string ManualUrlRow =
        $$"""{"provider":"manual","providers":{"manual":{"externalGatewayUrl":"{{PaddedManualUrl}}"} } }""";

    public static readonly string HandAppliedRow =
        $$"""{"provider":"kubernetes","providers":{"manual":{"externalGatewayUrl":"{{PaddedManualUrl}}"} } }""";

    public static readonly string[] ChainRows =
    [
        DockerRow,
        DockerUrlOverrideRow,
        DockerManualUrlRow,
        KubernetesRow,
        KubernetesNamespaceRow,
        ManualRow,
        ManualUrlRow,
        HandAppliedRow,
    ];

    public static JsonElement Row(string? manualExternalGatewayUrl = null, string? dockerGatewayUrl = null)
    {
        var providers = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (manualExternalGatewayUrl is not null)
        {
            providers["manual"] = new Dictionary<string, object?> { ["externalGatewayUrl"] = manualExternalGatewayUrl };
        }

        if (dockerGatewayUrl is not null)
        {
            providers["docker"] = new Dictionary<string, object?> { ["gatewayUrl"] = dockerGatewayUrl };
        }

        return JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["providers"] = providers });
    }
}
