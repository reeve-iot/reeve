using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.HostBootstrap;

public sealed class HostBootstrapParityTests
{
    private static readonly string[] Rows = GatewaySettingsRowData.Rows;

    private static readonly string[] OptionSets = GatewaySettingsRowData.OptionSets;

    public static TheoryData<string, string> RowsAndOptions()
    {
        var data = new TheoryData<string, string>();
        foreach (var row in Rows)
        {
            foreach (var options in OptionSets)
            {
                data.Add(row, options);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(RowsAndOptions))]
    public void Every_provider_gets_the_reference_base_url(string rowJson, string optionSet)
    {
        var configuration = Configuration(optionSet);
        var reeve = new GatewayBaseUrlBuilder(Options.Create(Bind(configuration)), () => null);
        var row = GatewaySettingsRow.From(JsonElement.Parse(rowJson));

        var recorded = string.Join(" | ", new[] { DockerProvider.Id, KubernetesProvider.Id, ManualProvider.Id, WorkloadProviderId.Parse("nomad") }
            .Select(provider => $"{provider}={reeve.BaseUrlFor(provider, row) ?? "(null)"}"));

        var key = rowJson + " @ " + optionSet;
        BaseUrlTable.Should().ContainKey(key);
        recorded.Should().Be(BaseUrlTable[key]);
    }

    [Fact]
    public void The_base_url_table_covers_the_rows_and_nothing_else()
        => BaseUrlTable.Keys.Should().BeEquivalentTo(Rows.SelectMany(row => OptionSets.Select(options => row + " @ " + options)));

    [Theory]
    [InlineData("wss://gw.example", "wss://gw.example/")]
    [InlineData("  wss://gw.example/  ", "wss://gw.example/")]
    [InlineData("WSS://GW.Example:443/base/", "wss://gw.example/base/")]
    [InlineData("https://gw.example:8443/ws/workloads", "https://gw.example:8443/ws/workloads")]
    [InlineData("ws://10.0.0.5:8080", "ws://10.0.0.5:8080/")]
    [InlineData("wss://gw.example/p?q=1", "wss://gw.example/p?q=1")]
    [InlineData("mailto:ops@example.com", "mailto:ops@example.com")]
    public void The_artifact_url_normalises_as_the_reference_preflight_does(string externalGatewayUrl, string expected)
    {
        var normalised = ArtifactGatewayUrl.Normalize(externalGatewayUrl);

        normalised.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("file:///srv/gateway")]
    [InlineData("gw.example")]
    public void An_unusable_artifact_url_is_unusable(string? externalGatewayUrl)
    {
        ExternalGatewayUrlValidation.Validate(externalGatewayUrl).Ok.Should().BeFalse();
        ArtifactGatewayUrl.Normalize(externalGatewayUrl).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"reeve":{"protocol":{"version":"1","minSupported":"1"},"apiSchema":"3"}}""", "[{\"name\":\"REEVE_API_SCHEMA\",\"kind\":\"Literal\",\"value\":\"3\",\"secretRef\":null,\"credentialId\":null}]")]
    [InlineData("""{"reeve":{"protocol":{"version":"1","minSupported":"1"}}}""", "[]")]
    [InlineData("""{"reeve":{"protocol":{"version":"1","minSupported":"1"},"apiSchema":null}}""", "[]")]
    [InlineData("""{"reeve":{"apiSchema":" "}}""", "[]")]
    [InlineData("""{"reeve":{"apiSchema":" 3 "}}""", "[{\"name\":\"REEVE_API_SCHEMA\",\"kind\":\"Literal\",\"value\":\" 3 \",\"secretRef\":null,\"credentialId\":null}]")]
    [InlineData("""{"reeve":{"apiSchema":3}}""", "[]")]
    [InlineData("""{"other":{"apiSchema":"3"}}""", "[]")]
    [InlineData("{}", "[]")]
    public void REEVE_API_SCHEMA_is_the_reference_value(string extensionsJson, string expected)
    {
        var workload = new WorkloadManifest
        {
            Id = "controller",
            DisplayName = "Controller",
            Image = new WorkloadImage { Ref = "ghcr.io/acme/controller", Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.SingleNode,
            Health = new WorkloadHealth { Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30 },
            Extensions = JsonSerializer.Deserialize<WorkloadExtensions>(extensionsJson)!,
        };

        var recorded = JsonSerializer.Serialize(ReeveHostEnv.Contribute(workload));

        recorded.Should().Be(expected);
    }

    private static IConfiguration Configuration(string optionSet)
    {
        var values = optionSet.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => $"{GatewayEndpointOptions.SectionName}:{kv[0]}", kv => (string?)kv[1]);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static GatewayEndpointOptions Bind(IConfiguration configuration)
    {
        var options = new GatewayEndpointOptions();
        configuration.GetSection(GatewayEndpointOptions.SectionName).Bind(options);
        return options;
    }

    private static readonly IReadOnlyDictionary<string, string> BaseUrlTable = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["null @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["null @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["null @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["null @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["null @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["null @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Docker\":{\"gatewayUrl\":\"ws://mixed-case\"}}} @ "] = "docker=ws://mixed-case | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Docker\":{\"gatewayUrl\":\"ws://mixed-case\"}}} @ BackendNamespace= "] = "docker=ws://mixed-case | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Docker\":{\"gatewayUrl\":\"ws://mixed-case\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://mixed-case | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Docker\":{\"gatewayUrl\":\"ws://mixed-case\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://mixed-case | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Docker\":{\"gatewayUrl\":\"ws://mixed-case\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://mixed-case | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Docker\":{\"gatewayUrl\":\"ws://mixed-case\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://mixed-case | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Kubernetes\":null}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Kubernetes\":null}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Kubernetes\":null}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Kubernetes\":null}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Kubernetes\":null}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"Kubernetes\":null}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"  ws://docker-override:1234  \"}}} @ "] = "docker=ws://docker-override:1234 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"  ws://docker-override:1234  \"}}} @ BackendNamespace= "] = "docker=ws://docker-override:1234 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"  ws://docker-override:1234  \"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://docker-override:1234 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"  ws://docker-override:1234  \"}}} @ BackendNamespace=backend-ns"] = "docker=ws://docker-override:1234 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"  ws://docker-override:1234  \"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://docker-override:1234 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"  ws://docker-override:1234  \"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://docker-override:1234 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\" \"},\"manual\":{\"externalGatewayUrl\":\" wss://ext.example \"}}} @ "] = "docker=wss://ext.example | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\" \"},\"manual\":{\"externalGatewayUrl\":\" wss://ext.example \"}}} @ BackendNamespace= "] = "docker=wss://ext.example | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\" \"},\"manual\":{\"externalGatewayUrl\":\" wss://ext.example \"}}} @ BackendNamespace=  padded-backend  "] = "docker=wss://ext.example | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\" \"},\"manual\":{\"externalGatewayUrl\":\" wss://ext.example \"}}} @ BackendNamespace=backend-ns"] = "docker=wss://ext.example | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\" \"},\"manual\":{\"externalGatewayUrl\":\" wss://ext.example \"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=wss://ext.example | kubernetes=ws://reeve.home.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\" \"},\"manual\":{\"externalGatewayUrl\":\" wss://ext.example \"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=wss://ext.example | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://docker\"},\"manual\":{\"externalGatewayUrl\":\"wss://ext.example\"}}} @ "] = "docker=ws://docker | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://docker\"},\"manual\":{\"externalGatewayUrl\":\"wss://ext.example\"}}} @ BackendNamespace= "] = "docker=ws://docker | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://docker\"},\"manual\":{\"externalGatewayUrl\":\"wss://ext.example\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://docker | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://docker\"},\"manual\":{\"externalGatewayUrl\":\"wss://ext.example\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://docker | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://docker\"},\"manual\":{\"externalGatewayUrl\":\"wss://ext.example\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://docker | kubernetes=ws://reeve.home.svc.cluster.local | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://docker\"},\"manual\":{\"externalGatewayUrl\":\"wss://ext.example\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://docker | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=wss://ext.example | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://first\"},\"DOCKER\":{\"gatewayUrl\":\"ws://last\"}}} @ "] = "docker=ws://last | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://first\"},\"DOCKER\":{\"gatewayUrl\":\"ws://last\"}}} @ BackendNamespace= "] = "docker=ws://last | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://first\"},\"DOCKER\":{\"gatewayUrl\":\"ws://last\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://last | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://first\"},\"DOCKER\":{\"gatewayUrl\":\"ws://last\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://last | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://first\"},\"DOCKER\":{\"gatewayUrl\":\"ws://last\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://last | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"docker\":{\"gatewayUrl\":\"ws://first\"},\"DOCKER\":{\"gatewayUrl\":\"ws://last\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://last | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"   \",\"namespace\":\"home\"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"   \",\"namespace\":\"home\"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"   \",\"namespace\":\"home\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"   \",\"namespace\":\"home\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"   \",\"namespace\":\"home\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"   \",\"namespace\":\"home\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.home.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"  ws://k8s-padded  \",\"namespace\":\"home\"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-padded | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"  ws://k8s-padded  \",\"namespace\":\"home\"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-padded | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"  ws://k8s-padded  \",\"namespace\":\"home\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-padded | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"  ws://k8s-padded  \",\"namespace\":\"home\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-padded | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"  ws://k8s-padded  \",\"namespace\":\"home\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://k8s-padded | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"  ws://k8s-padded  \",\"namespace\":\"home\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://k8s-padded | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"\",\"namespace\":\"home\"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"\",\"namespace\":\"home\"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"\",\"namespace\":\"home\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"\",\"namespace\":\"home\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"\",\"namespace\":\"home\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"\",\"namespace\":\"home\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.home.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"ws://k8s-override\"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-override | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"ws://k8s-override\"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-override | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"ws://k8s-override\"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-override | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"ws://k8s-override\"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://k8s-override | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"ws://k8s-override\"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://k8s-override | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"gatewayUrl\":\"ws://k8s-override\"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://k8s-override | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  \"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  \"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  \"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  \"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  \"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  \"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  padded  \"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  padded  \"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  padded  \"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  padded  \"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  padded  \"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.padded.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"kubernetes\":{\"namespace\":\"  padded  \"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.padded.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":{\"externalGatewayUrl\":\"   \"}}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":{\"externalGatewayUrl\":\"   \"}}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":{\"externalGatewayUrl\":\"   \"}}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":{\"externalGatewayUrl\":\"   \"}}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":{\"externalGatewayUrl\":\"   \"}}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":{\"externalGatewayUrl\":\"   \"}}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":null}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":null}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":null}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":null}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":null}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{\"manual\":null}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{\"providers\":{}} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{}} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{}} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{}} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{}} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{\"providers\":{}} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
        ["{} @ "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{} @ BackendNamespace= "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{} @ BackendNamespace=  padded-backend  "] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.padded-backend.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{} @ BackendNamespace=backend-ns"] = "docker=ws://reeve-backend:8080 | kubernetes=ws://reeve-backend.backend-ns.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{} @ BackendServiceName=reeve;DefaultNamespace=home"] = "docker=ws://reeve:8080 | kubernetes=ws://reeve.home.svc.cluster.local | manual=(null) | nomad=(null)",
        ["{} @ BackendServicePort=8443;BackendPort=9090"] = "docker=ws://reeve-backend:9090 | kubernetes=ws://reeve-backend.reeve.svc.cluster.local:8443 | manual=(null) | nomad=(null)",
    };
}
