using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceComponentImageOriginGateTests
{
    private static readonly IReadOnlyList<IWorkloadExtensionValidator> NoValidators = [];

    [Fact]
    public void Release_with_component_image_is_REJECTED()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeComponentWorkload("agent", component: "discovery-host")],
        };

        PluginRepositoryService.DeclaresComponentImage(deployment)
            .Should().BeTrue("no release may declare image.component; it must be rejected at install.");
    }

    [Fact]
    public void Release_with_component_on_ANY_workload_is_REJECTED()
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

        PluginRepositoryService.DeclaresComponentImage(deployment)
            .Should().BeTrue("a single workload using the component image form taints the deployment.");
    }

    [Fact]
    public void Release_without_component_image_is_ALLOWED()
    {
        var deployment = new DeploymentManifest
        {
            SchemaVersion = 1,
            Workloads = [MakeExternalWorkload("web")],
        };

        PluginRepositoryService.DeclaresComponentImage(deployment)
            .Should().BeFalse("a release that pins its image via ref+digest is unaffected by the gate.");
    }

    [Fact]
    public void A_non_deployment_plugin_is_ALLOWED()
    {
        PluginRepositoryService.DeclaresComponentImage(deployment: null)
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

        errors.Should().BeEmpty("the parser is context-free — it accepts image.component structurally; refusing it belongs to the install and the preview.");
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
