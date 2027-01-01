using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginWithoutDeclarationTests
{
    private const string Type = "acme-foo";
    private static readonly Guid Repository = Guid.NewGuid();

    private static string Manifest(string version, string protocol) => $$"""
    {
      "pluginTypeId": "{{Type}}",
      "version": "{{version}}",
      "displayName": "Acme",
      "dllAssetName": "AcmeFoo.dll",
      "sha256": "{{new string('a', 64)}}",
      "permissions": ["devices.read", "http.outbound"],
      "hosts": ["example.org"],
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "ref": "registry.example.com/acme/agent", "digest": "sha256:{{new string('0', 64)}}" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "{{protocol}}", "minSupported": "{{protocol}}" } } }
          }
        ]
      }
    }
    """;

    [Fact]
    public async Task An_installed_plugin_without_a_declaration_keeps_its_requested_permissions_and_its_deployment()
    {
        var installedJson = Manifest("1.0.0", protocol: "1");
        var installation = new PluginInstallation(Repository, Type, "1.0.0", Guid.Empty, DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(new string('b', 64), installedJson);
        var codeDeclares = new PluginManifestPermissions(["devices.read", "scenes.control"], [], [], []);

        var read = InstalledPluginManifest.TryParse(installedJson);
        var requested = PluginRequestedPermissionsResolver.OfInstallation(installation, releaseManifestJson: null, codeDeclares);
        var installations = Substitute.For<IPluginInstallationRecords>();
        installations.FindAsync(Type, Arg.Any<CancellationToken>()).Returns(installation);
        var workloads = await new ReeveWorkloadModuleManifestSource(
                Substitute.For<IPluginReleaseManifests>(),
                installations,
                new WorkloadManifestParseMemo(),
                NullLogger<ReeveWorkloadModuleManifestSource>.Instance)
            .GetAtVersionAsync(Repository.ToString("D"), Type, "1.0.0");
        var previous = await WorkloadDeploymentConsent.LoadInstalledDeploymentAsync(
            installation, Substitute.For<IPluginReleaseManifests>(), NullLogger.Instance, CancellationToken.None);
        var candidate = PluginReleaseManifest.ParseManifest(Manifest("2.0.0", protocol: "2")).Deployment;

        read.Should().NotBeNull();
        read!.Declared.Should().BeNull();
        read.DeclaredProblem.Should().BeNull();
        requested.Requested.Codes.Should().BeEquivalentTo(["devices.read", "http.outbound"], "the manifest's own set, not the code's");
        workloads.Refused.Should().BeFalse();
        workloads.Manifest.Should().NotBeNull();
        workloads.Manifest!.Workloads.Select(workload => workload.Id).Should().Equal("agent");
        previous.Should().NotBeNull();
        WorkloadDeploymentConsent.EvaluateDeploymentFeasibilityRefusal(previous, candidate, "1.0.0", "2.0.0")
            .Should().NotBeNullOrWhiteSpace("the feasibility gate of an update away from it still runs");
    }
}
