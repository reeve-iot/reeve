using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Tests.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Providers.Docker;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Network;

public sealed class DockerOperatorNetworkAttachmentTests
{
    private const string NetworkName = "lan0";

    private static readonly IReadOnlyDictionary<string, Func<string, IReadOnlyDictionary<string, WorkloadNetworkAttachmentDto>, NetworkAttachmentObservation>> HostSites =
        new Dictionary<string, Func<string, IReadOnlyDictionary<string, WorkloadNetworkAttachmentDto>, NetworkAttachmentObservation>>
        {
            ["install gate"] = WorkloadDeploymentConsent.ToAttachmentObservation,
            ["parameter edit gate"] = WorkloadParameterEditGate.Observe,
            ["install preview"] = WorkloadInstallPreviewService.ToObservation,
        };

    public static TheoryData<string> Sites => new(HostSites.Keys);

    [Theory]
    [MemberData(nameof(Sites))]
    public async Task An_existing_docker_network_passes_the_existence_check(string site)
    {
        var listing = Listing(new WorkloadNetworkAttachmentDto { Name = NetworkName });

        var evaluation = await EvaluateOnDockerAsync(HostSites[site](NetworkName, listing));

        evaluation.Checks.Single(c => c.Id == NetworkAttachmentCheckIds.Exists).Passed.Should().BeTrue();
        evaluation.Checks.Select(c => c.Id).Should().BeSubsetOf(NetworkAttachmentCheckIds.All);
        evaluation.HasBlockingError.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(Sites))]
    public async Task A_missing_docker_network_is_refused(string site)
    {
        var evaluation = await EvaluateOnDockerAsync(HostSites[site](NetworkName, Listing()));

        evaluation.Checks.Single(c => c.Id == NetworkAttachmentCheckIds.Exists).Passed.Should().BeFalse();
        evaluation.HasBlockingError.Should().BeTrue();
    }

    [Fact]
    public async Task An_install_onto_an_existing_docker_network_is_not_refused_by_the_network_gate()
    {
        using var rig = new OperatorNetworkInstallRig(DockerProvider.Id);
        rig.SeedRelease(OperatorNetworkManifestJson);
        rig.Enumeration.ListAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadNetworkAttachmentListResponse
        {
            Provider = DockerProvider.Id,
            Items = [new WorkloadNetworkAttachmentDto { Name = NetworkName }],
        });
        rig.Evaluator.EvaluateAsync(Arg.Any<NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new NetworkAttachmentEvaluation
            {
                Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present")],
            });

        var thrown = await Record.ExceptionAsync(() => rig.CreateService().InstallAsync(
            rig.ActorId,
            rig.RepositoryId,
            new Reeve.Contracts.InstallPluginFromRepositoryRequest(
                OperatorNetworkInstallRig.Version, "My Plugin", WorkloadConsentAcknowledged: true,
                DeploymentParameters: new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
                    [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = NetworkName,
                }),
            cancellationToken: CancellationToken.None));

        await rig.Evaluator.Received(1).EvaluateAsync(
            Arg.Is<NetworkAttachmentEvaluationRequest>(request => request.Attachments.Single().Name == NetworkName),
            Arg.Any<CancellationToken>());
        (thrown as Reeve.Application.Plugins.PluginInstallFailedException)?.Reason.Should().NotBe(
            PluginRepositoryService.NetworkAttachmentRefusedReason,
            "the network exists by name, and nothing behind the name is judged");
    }

    private static readonly string OperatorNetworkManifestJson = $$"""
    {
      "pluginTypeId": "{{OperatorNetworkInstallRig.PluginTypeId}}",
      "version": "{{OperatorNetworkInstallRig.Version}}",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "declared": {{Reeve.Tests.Shared.PluginFixtureEntry.DeclaredSection}},
      "minSdkVersion": "1.0.0",
      "sha256": "abc123def456abc123def456abc123def456abc123def456abc123def456abc1",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "adapter",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "single-node",
            "network": { "attachments": [ { "parameter": "net.iot" } ] },
            "parameters": [ { "name": "net.iot", "type": "networkAttachment" } ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private static IReadOnlyDictionary<string, WorkloadNetworkAttachmentDto> Listing(params WorkloadNetworkAttachmentDto[] items)
        => items.ToDictionary(i => i.Name, StringComparer.Ordinal);

    private static async Task<NetworkAttachmentEvaluation> EvaluateOnDockerAsync(NetworkAttachmentObservation observation)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new ConfigurationBuilder().Build();
        services.AddReeveWorkloads(configuration).AddDockerProvider();
        await using var provider = services.BuildServiceProvider();

        var registry = Substitute.For<IWorkloadProviderRegistry>();
        registry.Describe(Arg.Any<WorkloadProviderId>()).Returns(DockerProvider.Descriptor);
        var evaluator = new NetworkAttachmentEvaluator(registry, provider.GetServices<INetworkAttachmentSource>());

        return await evaluator.EvaluateAsync(new NetworkAttachmentEvaluationRequest
        {
            Provider = DockerProvider.Id,
            Mode = WorkloadNetworkMode.OperatorNetwork,
            Kind = WorkloadKind.Service,
            Attachments = [observation],
        });
    }
}
