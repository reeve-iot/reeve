using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Workloads.HostBootstrap;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Infrastructure.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Preview;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Manifest;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Core;
using Reeve.Workloads.Providers.Docker;

using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.Domain;
namespace Reeve.Infrastructure.Tests.Workloads.Preview;

public sealed class ConsentItemizerParityTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private static readonly Guid RepoId = Guid.NewGuid();
    private const string Version = "4.5.6";
    private const string AttachmentName = "iot-macvlan";

    [Fact]
    public async Task Both_itemizers_emit_the_same_code_set_for_the_same_pair()
    {
        var (profile, resolvedParameters) = ResolvePair();

        var previewCodes = await PreviewCodesAsync();

        var diffCodes = ConsentPrivilegeCatalog
            .Project(profile, resolvedParameters)
            .Select(i => i.Code)
            .ToList();

        previewCodes.Should().NotBeEmpty("a fixture that itemizes nothing would make this guard vacuous");
        diffCodes.Should().BeEquivalentTo(
            previewCodes,
            "both itemizers project from the ONE shared ConsentPrivilegeCatalog — for the SAME "
            + "(profile, resolvedParameters) pair they cannot disagree about a single code");
    }

    [Fact]
    public async Task Both_itemizers_agree_on_the_SEVERITY_of_every_shared_code()
    {
        var (profile, resolvedParameters) = ResolvePair();

        var previewBySeverity = (await PreviewItemsAsync())
            .ToDictionary(i => i.Code, i => i.Severity, StringComparer.Ordinal);
        var diffBySeverity = ConsentPrivilegeCatalog
            .Project(profile, resolvedParameters)
            .ToDictionary(i => i.Code, i => i.Severity, StringComparer.Ordinal);

        diffBySeverity.Should().BeEquivalentTo(
            previewBySeverity,
            "severity is Reeve-authored in the catalogue and nowhere else — an Info item dressed up as red on one "
            + "side only is exactly the consent-fatigue drift the Danger-only contract is narrowed to prevent");
    }

    [Fact]
    public async Task The_shared_code_set_contains_the_four_codes_the_diff_side_used_to_omit()
    {
        var previewCodes = await PreviewCodesAsync();

        previewCodes.Should().Contain(ConsentPrivilegeCatalog.Codes.HostPath);
        previewCodes.Should().Contain(ConsentPrivilegeCatalog.Codes.CallsBackendRest);
        previewCodes.Should().Contain(ConsentPrivilegeCatalog.Codes.Mdns);
        previewCodes.Should().Contain(ConsentPrivilegeCatalog.Codes.Ipv6Required);
    }

    private static (WorkloadPrivilegeRequirements Profile, IReadOnlyDictionary<string, string?> ResolvedParameters)
        ResolvePair()
    {
        using var doc = JsonDocument.Parse(ManifestJson);
        var deployment = DeploymentManifestParser.Parse(doc.RootElement.GetProperty("deployment"), NoValidators, out var errors);
        errors.Should().BeEmpty("the parity fixture must be a VALID manifest, or the guard proves nothing");

        var workload = deployment!.Workloads.Should().ContainSingle().Subject;
        var resolved = WorkloadParameterResolver.Resolve(workload, OperatorValues, KubernetesProvider.Descriptor);

        var nonNull = resolved
            .Where(kvp => kvp.Value is not null)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value!, StringComparer.Ordinal);
        var profile = WorkloadPrivilegeRequirements.FromWorkload(workload, nonNull);

        return (profile, resolved);
    }

    private static async Task<IReadOnlyList<string>> PreviewCodesAsync()
        => (await PreviewItemsAsync()).Select(i => i.Code).ToList();

    private static async Task<IReadOnlyList<ConsentPrivilegeItem>> PreviewItemsAsync()
    {
        var svc = BuildPreviewService();
        var response = await svc.GetConsentPreviewAsync(RepoId, Version, OperatorValues);

        response.Ok.Should().BeTrue("a blocked preview itemizes nothing and would make the parity guard vacuous");
        return response.Workloads.Should().ContainSingle().Subject.Privileges;
    }

    private static WorkloadInstallPreviewService BuildPreviewService()
    {
        var source = Substitute.For<IWorkloadReleaseManifestSource>();
        source.TryGetAsync(RepoId, Version, Arg.Any<CancellationToken>())
            .Returns(new WorkloadReleaseManifest { ManifestJson = ManifestJson, PluginArtifactRegistryHost = "ghcr.io" });

        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = KubernetesProvider.Id,
            AutoDetected = true,
            Providers = [],
        });

        var registry = Substitute.For<IWorkloadProviderRegistry>();
        registry.Describe(Arg.Any<WorkloadProviderId>())
            .Returns(call => ShippedWorkloadProviders.Describe(call.Arg<WorkloadProviderId>()));
        var provider = Substitute.For<IWorkloadProvider>();
        provider.Provider.Returns(KubernetesProvider.Id);
        provider.PreflightAsync(Arg.Any<WorkloadDesiredSpec>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadPreflightResult.Ok());
        registry.TryResolve(Arg.Any<WorkloadProviderId>()).Returns(provider);

        var enumeration = Substitute.For<INetworkAttachmentEnumerationService>();

        var evaluator = Substitute.For<INetworkAttachmentEvaluator>();
        evaluator.EvaluateAsync(Arg.Any<NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(NetworkAttachmentEvaluation.NotEvaluated);

        return new WorkloadInstallPreviewService(
            source,
            settings,
            registry,
            new WorkloadResourceNamerRegistry([DockerResourceNamer.Instance]),
            enumeration,
            evaluator,
            Options.Create(new ProductImageOptions()),
            Options.Create(new Reeve.Infrastructure.Configuration.TlsOptions()),
            GatewaySettingsDoubles.Answering(GatewaySettingsRow.Empty),
            new Reeve.Infrastructure.Workloads.HostBootstrap.GatewayBaseUrlBuilder(Options.Create(new Reeve.Infrastructure.Workloads.HostBootstrap.GatewayEndpointOptions())),
            NullLogger<WorkloadInstallPreviewService>.Instance);
    }

    private static readonly IReadOnlyDictionary<string, string?> OperatorValues = new Dictionary<string, string?>(StringComparer.Ordinal)
    {
        ["network.mode"] = "operatorNetwork",
        ["network.attachments"] = AttachmentName,
        ["lan"] = AttachmentName,
    };

    private const string ManifestJson = """
        {
          "pluginTypeId": "acme.zwave",
          "displayName": "Acme Z-Wave",
          "deployment": {
            "schemaVersion": 1,
            "workloads": [
              {
                "id": "radio",
                "displayName": "Radio",
                "image": { "ref": "ghcr.io/acme/radio", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000", "platforms": ["linux/amd64"] },
                "kind": "service",
                "privileges": {
                  "privileged": true,
                  "runAsRoot": true,
                  "hostDbus": true,
                  "tunDevice": true,
                  "callsBackendRest": true,
                  "capabilities": ["NET_ADMIN", "SYS_ADMIN"],
                  "devices": [ { "parameter": "serialPath" } ],
                  "hostPaths": [ { "parameter": "serialDir", "mountPath": "/dev/serial" } ],
                  "nodeLocalState": { "subdir": "bindkeys", "criticality": "critical", "description": "bonded device keys" }
                },
                "network": {
                  "mdns": true,
                  "ipv6Required": true,
                  "attachments": [ { "parameter": "lan" } ]
                },
                "parameters": [
                  { "name": "serialPath", "type": "devicePath", "default": "/dev/ttyUSB0" },
                  { "name": "serialDir", "type": "hostPath", "default": "/dev/serial" },
                  { "name": "lan", "type": "networkAttachment" }
                ],
                "health": { "mode": "container" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;
}
