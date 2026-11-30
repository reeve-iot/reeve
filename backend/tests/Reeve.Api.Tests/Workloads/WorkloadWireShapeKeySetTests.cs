using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Core;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using LibraryProbeResult = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderProbeResult;

namespace Reeve.Api.Tests.Workloads;

public sealed class WorkloadWireShapeKeySetTests
{
    private static readonly JsonSerializerOptions ApiJson = new JsonOptions().JsonSerializerOptions;
    private static readonly Guid InstanceId = new("6f1c2a4e-3b5d-4c7e-9a1f-2d3e4f5a6b7c");

    private static IEnumerable<string> Item(int i, string error, string secretOneLiner) =>
    [
        $"workloads[{i}].workloadId:string",
        $"workloads[{i}].format:string",
        $"workloads[{i}].primaryContent:string",
        $"workloads[{i}].error:{error}",
        $"workloads[{i}].secretOneLiner:{secretOneLiner}",
        $"workloads[{i}].notes:array",
    ];

    private static readonly string[] ArtifactHead =
    [
        "instanceId:string",
        "format:string",
        "externalGatewayUrl:string",
        "externalGatewayUrlWarnings:array",
        "tokenRevealed:bool",
        "workloads:array",
    ];

    private static readonly Dictionary<string, string[]> ArtifactTable = new()
    {
        ["plain"] = [.. ArtifactHead, .. Item(0, "null", "null")],
        ["revealed"] = [.. ArtifactHead, .. Item(0, "null", "string")],
        ["item-error"] = [.. ArtifactHead, .. Item(0, "null", "null"), .. Item(1, "string", "null")],
    };

    private static string[] Probe(
        string message, string k8s, string storageClasses, string psa, string docker, string gateway, string warnings)
    {
        var keys = new List<string>
        {
            "provider:string",
            "probeAvailable:bool",
            $"message:{message}",
            $"canListNodes:{k8s}",
            $"storageClasses:{storageClasses}",
            $"psaEnforcementLabels:{psa}",
        };
        if (psa == "object")
            keys.Add("psaEnforcementLabels.enforce:string");
        keys.AddRange(
        [
            $"apiServerReachable:{k8s}",
            $"connectionFailed:{k8s}",
            $"dockerApiVersion:{docker}",
            $"registryPullAuthResult:{docker}",
            $"gatewayReachable:{gateway}",
            $"webSocketUpgradeSupported:{gateway}",
            $"warnings:{warnings}",
        ]);
        return [.. keys];
    }

    private static readonly Dictionary<string, string[]> ProbeTable = new()
    {
        ["docker"] = Probe("string", "null", "null", "null", "string", "null", "null"),
        ["kubernetes"] = Probe("null", "bool", "array", "object", "null", "null", "null"),
        ["manual"] = Probe("string", "null", "null", "null", "null", "bool", "array"),
    };

    public static TheoryData<string> ArtifactVariants => new(ArtifactTable.Keys);

    public static TheoryData<string> ProbeVariants => new(ProbeTable.Keys);

    [Theory]
    [MemberData(nameof(ArtifactVariants))]
    public async Task The_artifact_response_carries_the_reference_key_set(string variant)
    {
        var json = await RenderAsync(ArtifactResult(variant));

        KeySet(json).Should().Equal(ArtifactTable[variant]);
    }

    [Theory]
    [MemberData(nameof(ProbeVariants))]
    public async Task The_probe_result_carries_the_reference_key_set(string variant)
    {
        var json = await ProbeAsync(ProbeResult(variant));

        KeySet(json).Should().Equal(ProbeTable[variant]);
    }

    private static WorkloadArtifactRenderResult ArtifactResult(string variant)
    {
        var compose = WorkloadArtifactFormatId.Parse("compose");
        var kubernetes = WorkloadArtifactFormatId.Parse("kubernetes");
        return variant switch
        {
            "plain" => new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = compose,
                Workloads = [Rendered("controller", compose, secretOneLiner: null)],
            },
            "revealed" => new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = kubernetes,
                SecretsRevealed = true,
                Workloads = [Rendered("controller", kubernetes, "kubectl create secret generic reeve-wl --from-literal=t=x")],
            },
            "item-error" => new WorkloadArtifactRenderResult
            {
                Outcome = WorkloadArtifactRenderOutcome.Success,
                Format = compose,
                Workloads =
                [
                    Rendered("controller", compose, secretOneLiner: null),
                    new RenderedWorkloadArtifactItem { WorkloadId = "bridge", Error = "render faulted" },
                ],
            },
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
    }

    private static RenderedWorkloadArtifactItem Rendered(string id, WorkloadArtifactFormatId format, string? secretOneLiner) => new()
    {
        WorkloadId = id,
        Artifact = new RenderedWorkloadArtifact
        {
            Format = format,
            PrimaryContent = "services: {}",
            SecretOneLiner = secretOneLiner,
            Notes = ["chmod 600 the env file"],
        },
    };

    private static LibraryProbeResult ProbeResult(string variant) => variant switch
    {
        "docker" => new LibraryProbeResult
        {
            Provider = DockerProvider.Id,
            ProbeAvailable = true,
            Message = "Docker daemon reachable.",
            DockerApiVersion = "1.45",
            RegistryPullAuthResult = "ok",
        },
        "kubernetes" => new LibraryProbeResult
        {
            Provider = KubernetesProvider.Id,
            ProbeAvailable = true,
            CanListNodes = true,
            StorageClasses = ["local-path"],
            PsaEnforcementLabels = new Dictionary<string, string> { ["enforce"] = "restricted" },
            ApiServerReachable = true,
            ConnectionFailed = false,
        },
        "manual" => new LibraryProbeResult
        {
            Provider = ManualProvider.Id,
            ProbeAvailable = true,
            Message = "Gateway reachable.",
        },
        _ => throw new ArgumentOutOfRangeException(nameof(variant)),
    };

    private static async Task<JsonNode> RenderAsync(WorkloadArtifactRenderResult result)
    {
        var artifacts = Substitute.For<IWorkloadArtifactService>();
        artifacts.RenderAsync(InstanceId, Arg.Any<WorkloadArtifactFormatId>(), Arg.Any<bool>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(result);
        var controller = new WorkloadsController(
            Substitute.For<IWorkloadInstanceRepository>(), Substitute.For<IWorkloadProviderRegistry>(),
            Substitute.For<IWorkloadOperationsService>(), Substitute.For<IWorkloadParameterEditGate>(),
            Substitute.For<IWorkloadReferenceRolloutService>(),
            Substitute.For<IWorkloadProviderSwitchService>(), Substitute.For<IActiveWorkloadIntentProvider>(),
            Substitute.For<IWorkloadTokenService>(), artifacts, Substitute.For<IWorkloadSessionDiagnosticsReader>(),
            GatewaySettingsDoubles.Reader("ws://gw.example"), Substitute.For<IWorkloadDeploymentContextSource>(),
            Substitute.For<IWorkloadVolumeStatusReader>(), Substitute.For<IWorkloadVolumeResizeService>(),
            Substitute.For<IWorkloadResourceLimitsService>(), Substitute.For<IAuthorizationService>(),
            Substitute.For<IPinnedNetworkDriftReader>(),
            Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var response = await controller.GetArtifacts(InstanceId, result.Format.Value, CancellationToken.None);

        return Serialize(response.Should().BeOfType<OkObjectResult>().Subject.Value);
    }

    private static async Task<JsonNode> ProbeAsync(LibraryProbeResult probe)
    {
        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.TestAsync(Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>()).Returns(probe);
        var controller = new WorkloadOrchestratorSettingsController(
            settings, Substitute.For<IWorkloadSessionDiagnosticsReader>(), Substitute.For<IWorkloadSessionRegistry>(),
            Substitute.For<IWorkloadConsentEnforcer>(), GatewaySettingsDoubles.Reader("ws://gw.example"),
            Substitute.For<IWorkloadOrchestratorSettingsWriter>(),
            Substitute.For<IWorkloadOrchestratorSettingsRules>(),
            Substitute.For<Reeve.Infrastructure.Workloads.ManagedState.IWorkloadManagedStateReader>(),
            Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Contracts.Workloads.WorkloadProvidersConfig>>(),
            Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Contracts.Workloads.WorkloadOrchestratorConfig>>(),
            GatewaySettingsDoubles.BaseUrls(),
            GatewaySettingsDoubles.ManualProbe(Reeve.Infrastructure.Workloads.HostBootstrap.GatewayUpgradeOutcome.Upgraded()),
            NullLogger<WorkloadOrchestratorSettingsController>.Instance);

        var response = await controller.Test(probe.Provider, CancellationToken.None);

        return Serialize(response.Result.Should().BeOfType<OkObjectResult>().Subject.Value);
    }

    private static JsonNode Serialize(object? value)
        => JsonNode.Parse(JsonSerializer.Serialize(value, value?.GetType() ?? typeof(object), ApiJson))!;

    private static List<string> KeySet(JsonNode node)
    {
        var keys = new List<string>();
        Walk(node, prefix: null, keys);
        return keys;
    }

    private static void Walk(JsonNode? node, string? prefix, List<string> keys)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    var path = prefix is null ? name : $"{prefix}.{name}";
                    keys.Add($"{path}:{Kind(child)}");
                    if (child is JsonObject)
                        Walk(child, path, keys);
                    else if (child is JsonArray array)
                        for (var i = 0; i < array.Count; i++)
                            if (array[i] is JsonObject)
                                Walk(array[i], $"{path}[{i}]", keys);
                }
                break;
        }
    }

    private static string Kind(JsonNode? node) => node?.GetValueKind() switch
    {
        null or JsonValueKind.Null => "null",
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        var other => other.ToString()!,
    };
}
