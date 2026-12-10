using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginWithoutDeclarationTests : IDisposable
{
    private const string Type = "acme-foo";
    private static readonly Guid Repository = Guid.NewGuid();
    private readonly string root = Path.Combine(Path.GetTempPath(), "reeve-undeclared-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Manifest(string version, string protocol) => $$"""
    {
      "pluginTypeId": "{{Type}}",
      "version": "{{version}}",
      "displayName": "Acme",
      "loader": "native",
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
        var directory = Path.Combine(root, Repository.ToString("D"), "1.0.0");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, InstalledPluginManifest.FileName), installedJson);
        var installation = new PluginInstallation(Repository, Type, "1.0.0", Guid.Empty, DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(new string('b', 64), installedJson);
        var codeDeclares = new PluginManifestPermissions(["devices.read", "scenes.control"], [], [], []);

        var read = InstalledPluginManifest.TryRead(directory);
        var requested = PluginRequestedPermissionsResolver.OfInstallation(installation, releaseManifestJson: null, codeDeclares);
        var workloads = await new ReeveWorkloadModuleManifestSource(
                Substitute.For<IPluginReleaseManifests>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions { PluginsDirectory = root }),
                new InstalledPluginManifestCache(),
                new WorkloadManifestParseMemo(),
                NullLogger<ReeveWorkloadModuleManifestSource>.Instance)
            .GetAtVersionAsync(Repository.ToString("D"), Type, "1.0.0");
        var previous = await WorkloadDeploymentConsent.LoadInstalledDeploymentAsync(
            installation, Substitute.For<IPluginReleaseManifests>(), NullLogger.Instance, CancellationToken.None);
        var candidate = PluginReleaseManifest.ParseManifest(Manifest("2.0.0", protocol: "2")).Deployment;
        var baseline = await PluginUpdateSnapshots.PreviousSnapshotAsync(
            Path.Combine(root, Repository.ToString("D")), Type, "2.0.0", [installation], NullLogger.Instance, CancellationToken.None);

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
        baseline.Should().NotBeNull("the anomaly baseline of an update away from it is this version, not a fresh install");
        baseline!.Version.Should().Be("1.0.0");
    }
}
