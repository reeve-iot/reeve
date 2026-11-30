using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.PluginDev;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Core.Rendering;
using Reeve.Workloads.Manifest;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Docker.Rendering;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Kubernetes.Rendering;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.PluginDev.Tests;

public sealed class DeployRenderTests
{
    private static readonly string FixtureDir = Path.Combine(AppContext.BaseDirectory, "fixtures");
    private const string PluginTypeId = "example.bluetooth";
    private const string GatewayUrl = "wss://reeve.test.local/gw";

    private static readonly Microsoft.Extensions.Logging.ILogger NullLog =
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    private static (WorkloadManifest workload, IReadOnlyList<WorkloadManifest> all) LoadBluetooth()
    {
        var section = DeployManifestLoader.Load(Path.Combine(FixtureDir, "deployment-bluetooth.json"));
        var deployment = DeploymentManifestParser.Parse(section.Element, Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered, out var errors);
        errors.Should().BeEmpty("the bluetooth fixture is a valid example");
        deployment.Should().NotBeNull();
        return (deployment!.Workloads[0], deployment.Workloads);
    }

    private static readonly IReadOnlyDictionary<string, string?> BleParams = new Dictionary<string, string?>
    {
        ["nodeSelector"] = "reeve-iot.dev/ble=true",
        ["adapterName"] = "hci0",
    };

    [Fact]
    public void A_declared_pair_contract_is_rendered_as_the_env_the_backend_forces()
    {
        var (workload, all) = LoadBluetooth();
        using var doc = JsonDocument.Parse(
            """{ "protocol": { "version": "1", "minSupported": "1" }, "apiSchema": "3" }""");
        var declaring = workload with
        {
            Extensions = new WorkloadExtensions
            {
                ByNamespace = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["reeve"] = doc.RootElement.Clone(),
                },
            },
        };

        var spec = DeploySpecBuilder.Build(
            declaring, all, KubernetesProvider.Id, GatewayUrl, PluginTypeId, BleParams);

        var env = spec.Env.Should().ContainSingle(e => e.Name == "REEVE_API_SCHEMA").Subject;
        env.Kind.Should().Be(ResolvedEnvKind.Literal);
        env.Value.Should().Be("3");
    }

    [Fact]
    public void A_workload_declaring_no_pair_contract_renders_no_such_env()
    {
        var (workload, all) = LoadBluetooth();

        var spec = DeploySpecBuilder.Build(workload, all, KubernetesProvider.Id, GatewayUrl, PluginTypeId, BleParams);

        spec.Env.Should().NotContain(e => e.Name == "REEVE_API_SCHEMA");
    }

    [Theory]
    [InlineData("kubernetes", "kubernetes", "kubernetes")]
    [InlineData("compose", "compose", "docker")]
    [InlineData("manual", "helm-values", "manual")]
    public void Provider_maps_to_the_right_format_and_desired_spec_provider(
        string arg, string expectedFormat, string expectedProvider)
    {
        DeployCommand.TryMapProvider(arg, out var format, out var provider, out _).Should().BeTrue();
        format.Should().Be(WorkloadArtifactFormatId.Parse(expectedFormat));
        provider.Should().Be(WorkloadProviderId.Parse(expectedProvider));
    }

    [Fact]
    public void An_unknown_provider_is_rejected()
    {
        DeployCommand.TryMapProvider("nonsense", out _, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void Compose_render_produces_a_compose_service_with_host_network_and_caps()
    {
        var (workload, all) = LoadBluetooth();
        var spec = DeploySpecBuilder.Build(workload, all, DockerProvider.Id, GatewayUrl, PluginTypeId, BleParams);
        var content = DeployCommand.BuildRendererRegistry()
            .Render(ComposeArtifactRenderer.FormatId, spec, External()).PrimaryContent;

        content.Should().Contain("services:");
        content.Should().Contain("image: \"registry.example.com:5000/reeve/bluetooth-adapter@sha256:2222222222222222222222222222222222222222222222222222222222222222\"");
        content.Should().Contain("network_mode: host");
        content.Should().Contain("- NET_ADMIN");
        content.Should().Contain($"\"REEVE_GATEWAY_URL\": \"{GatewayUrl}/ws/workloads/{spec.InstanceId:D}\"");
    }

    [Fact]
    public void Kubernetes_render_produces_a_deployment_and_never_inlines_the_token()
    {
        var (workload, all) = LoadBluetooth();
        var spec = DeploySpecBuilder.Build(workload, all, KubernetesProvider.Id, GatewayUrl, PluginTypeId, BleParams);
        var rendered = DeployCommand.BuildRendererRegistry()
            .Render(KubernetesArtifactRenderer.FormatId, spec, Reveal(DeployCommand.PlaceholderToken));

        rendered.PrimaryContent.Should().Contain("kind: Deployment");
        rendered.PrimaryContent.Should().Contain("secretKeyRef");
        rendered.PrimaryContent.Should().NotContain(DeployCommand.PlaceholderToken,
            "the k8s manifest body never carries the token — it lives in the separate secret one-liner");
        rendered.SecretOneLiner.Should().NotBeNull();
        rendered.SecretOneLiner.Should().Contain("kubectl create secret");
        rendered.SecretOneLiner.Should().Contain(DeployCommand.PlaceholderToken);
    }

    [Fact]
    public void Manual_render_produces_a_helm_values_fragment()
    {
        var (workload, all) = LoadBluetooth();
        var spec = DeploySpecBuilder.Build(workload, all, ManualProvider.Id, GatewayUrl, PluginTypeId, BleParams);
        var content = DeployCommand.BuildRendererRegistry()
            .Render(HelmValuesArtifactRenderer.FormatId, spec, External()).PrimaryContent;

        content.Should().Contain("image:");
        content.Should().Contain("hostNetwork: true");
        content.Should().Contain("persistence:");
        content.Should().Contain("nodeSelector:");
    }

    [Theory]
    [InlineData("compose", "docker")]
    [InlineData("kubernetes", "kubernetes")]
    [InlineData("helm-values", "manual")]
    [InlineData("env", "manual")]
    public void CLI_render_is_byte_identical_to_the_backend_renderer_for_the_same_spec(
        string formatId, string provider)
    {
        var format = WorkloadArtifactFormatId.Parse(formatId);
        var (workload, all) = LoadBluetooth();
        var spec = DeploySpecBuilder.Build(
            workload, all, WorkloadProviderId.Parse(provider), GatewayUrl, PluginTypeId, BleParams);
        var options = Reveal("rwt_paritytoken");

        var viaCli = DeployCommand.BuildRendererRegistry().Render(format, spec, options);

        IWorkloadArtifactRenderer backendRenderer = formatId switch
        {
            "compose" => new ComposeArtifactRenderer(),
            "kubernetes" => new KubernetesArtifactRenderer(),
            "helm-values" => new HelmValuesArtifactRenderer(),
            "env" => new EnvArtifactRenderer(),
            _ => throw new InvalidOperationException(),
        };
        var viaBackend = backendRenderer.Render(spec, options);

        viaCli.PrimaryContent.Should().Be(viaBackend.PrimaryContent,
            $"the CLI must REUSE the backend {format} renderer, not fork one — the primary content must match byte-for-byte");
        viaCli.SecretOneLiner.Should().Be(viaBackend.SecretOneLiner);
        viaCli.Notes.Should().BeEquivalentTo(viaBackend.Notes);
    }

    [Fact]
    public void The_registry_carries_all_four_production_formats()
    {
        DeployCommand.BuildRendererRegistry().SupportedFormats
            .Should().BeEquivalentTo(new[]
            {
                ComposeArtifactRenderer.FormatId,
                KubernetesArtifactRenderer.FormatId,
                HelmValuesArtifactRenderer.FormatId,
                EnvArtifactRenderer.FormatId,
            });
    }

    [Fact]
    public void Repeated_renders_are_byte_stable()
    {
        var (workload, all) = LoadBluetooth();
        var spec1 = DeploySpecBuilder.Build(workload, all, KubernetesProvider.Id, GatewayUrl, PluginTypeId, BleParams);
        var spec2 = DeploySpecBuilder.Build(workload, all, KubernetesProvider.Id, GatewayUrl, PluginTypeId, BleParams);

        var r1 = DeployCommand.BuildRendererRegistry().Render(KubernetesArtifactRenderer.FormatId, spec1, External());
        var r2 = DeployCommand.BuildRendererRegistry().Render(KubernetesArtifactRenderer.FormatId, spec2, External());
        r1.PrimaryContent.Should().Be(r2.PrimaryContent, "a deterministic instance id keeps author renders diffable");
    }

    [Fact]
    public async Task Deploy_render_writes_one_file_per_workload_to_the_out_dir()
    {
        var outDir = Path.Combine(Path.GetTempPath(), $"reeve-render-{Guid.NewGuid():N}");
        var path = Path.Combine(FixtureDir, "deployment-bluetooth.json");

        var exit = await DeployCommand.RunAsync(
            new[] { "render", path, "--provider", "kubernetes", "--plugin-type-id", PluginTypeId,
                    "--params", "{\"nodeSelector\":\"reeve-iot.dev/ble=true\"}", "--out", outDir },
            NullLog);

        exit.Should().Be(0);
        File.Exists(Path.Combine(outDir, "ble-adapter.k8s.yaml")).Should().BeTrue();
        File.ReadAllText(Path.Combine(outDir, "ble-adapter.k8s.yaml")).Should().Contain("kind: Deployment");
    }

    [Fact]
    public async Task Deploy_render_rejects_an_invalid_manifest_with_exit_1()
    {
        var bad = Path.Combine(Path.GetTempPath(), $"reeve-badrender-{Guid.NewGuid():N}.json");
        File.WriteAllText(bad, """
        { "schemaVersion": 1, "workloads": [ { "id": "w", "displayName": "W",
          "image": { "ref": "r", "digest": "latest" },
          "kind": "service", "health": { "mode": "container" }, "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } } } ] }
        """);

        var exit = await DeployCommand.RunAsync(new[] { "render", bad, "--provider", "compose" }, NullLog);
        exit.Should().Be(1, "render never emits artifacts for an invalid deployment section");
    }

    [Fact]
    public async Task Deploy_render_requires_a_provider()
    {
        var path = Path.Combine(FixtureDir, "deployment-bluetooth.json");
        var exit = await DeployCommand.RunAsync(new[] { "render", path }, NullLog);
        exit.Should().Be(2, "a missing --provider is a usage error");
    }

    private static WorkloadArtifactRenderOptions External() => new() { ExternalSecretMode = true };

    private static WorkloadArtifactRenderOptions Reveal(string token) => new()
    {
        RevealedCredentials = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Reeve.Infrastructure.Workloads.HostBootstrap.ReeveCredentials.GatewayToken] = token,
        },
        ExternalSecretMode = false,
    };
}
