using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceComponentImageOriginGateTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    private static readonly Guid ExternalRepositoryId = new("11111111-1111-1111-1111-111111111111");

    [Fact]
    public void External_repository_with_component_image_is_REJECTED()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeComponentWorkload("agent", component: "discovery-host")],
        };

        PluginRepositoryService.ShouldRejectReservedComponentImage(ExternalRepositoryId, deployment)
            .Should().BeTrue("image.component is reserved for bundled product workloads — an external plugin declaring it must be rejected at install.");
    }

    [Fact]
    public void External_repository_with_component_on_ANY_workload_is_REJECTED()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads =
            [
                MakeExternalWorkload("web"),
                MakeComponentWorkload("agent", component: "virtual-devices"),
            ],
        };

        PluginRepositoryService.ShouldRejectReservedComponentImage(ExternalRepositoryId, deployment)
            .Should().BeTrue("a single workload using the reserved product-image form taints the external deployment.");
    }

    [Fact]
    public void Bundled_repository_with_component_image_is_ALLOWED()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeComponentWorkload("agent", component: "discovery-host")],
        };

        PluginRepositoryService.ShouldRejectReservedComponentImage(PluginGrant.BundledRepositoryId, deployment)
            .Should().BeFalse("image.component is the intended form for bundled/system product workloads.");
    }

    [Fact]
    public void External_repository_without_component_image_is_ALLOWED()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeExternalWorkload("web")],
        };

        PluginRepositoryService.ShouldRejectReservedComponentImage(ExternalRepositoryId, deployment)
            .Should().BeFalse("an external plugin that pins its image via ref+digest is unaffected by the origin gate.");
    }

    [Fact]
    public void A_non_deployment_plugin_is_ALLOWED()
    {
        PluginRepositoryService.ShouldRejectReservedComponentImage(ExternalRepositoryId, deployment: null)
            .Should().BeFalse("a plugin with no deployment section has no workload image to gate.");
    }

    [Fact]
    public void The_parser_accepts_image_component_regardless_of_origin()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
        {
          "schemaVersion": 1,
          "workloads": [
            {
              "id": "agent",
              "displayName": "Agent",
              "image": { "component": "discovery-host" },
              "kind": "service",
              "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }
          ]
        }
        """);

        var parsed = DeploymentManifestParser.Parse(doc.RootElement, NoValidators, out var errors);

        errors.Should().BeEmpty("the parser is context-free — it accepts image.component structurally for both the bundled and external forms; the origin decision belongs to the install choke point.");
        parsed!.Workloads[0].Image.Component.Should().Be("discovery-host");
        parsed.Workloads[0].Image.Ref.Should().BeEmpty();
    }

    private static WorkloadManifest MakeComponentWorkload(string id, string component) => new()
    {
        Id = id,
        DisplayName = id,
        Image = new WorkloadImage { Component = component, Ref = string.Empty, Digest = string.Empty },
        Kind = WorkloadKind.Service,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    private static WorkloadManifest MakeExternalWorkload(string id) => new()
    {
        Id = id,
        DisplayName = id,
        Image = new WorkloadImage { Ref = "registry.example.com/acme/img", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.Service,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };
}
