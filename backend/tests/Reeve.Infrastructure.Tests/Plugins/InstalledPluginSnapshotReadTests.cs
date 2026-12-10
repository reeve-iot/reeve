using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginSnapshotReadTests
{
    private const string Type = "acme-foo";
    private const string Read = "devices.read";
    private const string Scenes = "scenes.control";
    private static readonly Guid Repository = Guid.NewGuid();
    private static readonly PluginManifestPermissions DeclaredByCode = new([Read, Scenes], [], [], []);

    private static string Manifest(string workload, params string[] permissions) => $$"""
        {
          "pluginTypeId": "{{Type}}", "version": "1.0.0", "displayName": "Acme", "dllAssetName": "AcmeFoo.dll",
          "sha256": "{{new string('a', 64)}}", "permissions": {{System.Text.Json.JsonSerializer.Serialize(permissions)}},
          "deployment": {
            "schemaVersion": 1,
            "workloads": [{
              "id": "{{workload}}", "displayName": "W",
              "image": { "ref": "registry.example.com/acme/w", "digest": "sha256:{{new string('0', 64)}}" },
              "kind": "service", "health": { "mode": "container" },
              "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
            }]
          }
        }
        """;

    private static PluginInstallation Record(string? snapshot, string version = "1.0.0")
    {
        var installation = new PluginInstallation(Repository, Type, version, Guid.Empty, DateTimeOffset.UnixEpoch);
        if (snapshot is not null)
            installation.SetArtifactSnapshot(new string('a', 64), snapshot);
        return installation;
    }

    private static IPluginReleaseManifests Releases(string? manifest)
    {
        var releases = Substitute.For<IPluginReleaseManifests>();
        releases.ReadManifestJsonAsync(Repository, "1.0.0", Arg.Any<CancellationToken>()).Returns(manifest);
        return releases;
    }

    [Fact]
    public async Task A_narrowed_grant_on_an_installed_plugin_whose_release_rows_are_gone_stays_narrowed()
    {
        var resolved = await PluginRequestedPermissionsResolver.ResolveInstalledAsync(
            [Record(snapshot: null)], Type, DeclaredByCode, Releases(null), CancellationToken.None);

        resolved.Should().NotBeNull("a recorded installation is resolved from the record, not guessed from the catalogue");
        resolved!.Value.RepositoryId.Should().Be(Repository, "a recorded installation is never the bundled sentinel");
        PluginEffectiveGrant.Resolve(resolved.Value.RepositoryId, resolved.Value.Requested,
                (new[] { Read }, Array.Empty<string>(), Array.Empty<string>()))
            .Codes.Should().BeEquivalentTo([Read], "the operator narrowed the grant and the repository is gone");
    }

    [Fact]
    public async Task An_installed_plugin_with_no_grant_row_and_no_release_rows_runs_with_nothing()
    {
        var resolved = await PluginRequestedPermissionsResolver.ResolveInstalledAsync(
            [Record(snapshot: null)], Type, DeclaredByCode, Releases(null), CancellationToken.None);

        PluginEffectiveGrant.Resolve(resolved!.Value.RepositoryId, resolved.Value.Requested, stored: null)
            .Codes.Should().BeEmpty();
    }

    [Fact]
    public async Task A_record_with_a_snapshot_never_reads_a_release_row()
    {
        var releases = Releases(Manifest("from-release", Read, Scenes));

        var resolved = await PluginRequestedPermissionsResolver.ResolveInstalledAsync(
            [Record(Manifest("from-snapshot", Read))], Type, DeclaredByCode, releases, CancellationToken.None);

        resolved!.Value.Requested.Codes.Should().BeEquivalentTo([Read]);
        await releases.DidNotReceiveWithAnyArgs().ReadManifestJsonAsync(default, default!, default);
    }

    [Fact]
    public async Task A_type_with_no_installation_record_is_left_to_the_catalogue()
    {
        var resolved = await PluginRequestedPermissionsResolver.ResolveInstalledAsync(
            [], Type, DeclaredByCode, Releases(Manifest("from-release", Read)), CancellationToken.None);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task The_update_feasibility_gate_reads_the_installed_deployment_from_the_record_not_from_a_release_row()
    {
        var releases = Releases(Manifest("from-release", Read));

        var deployment = await WorkloadDeploymentConsent.LoadInstalledDeploymentAsync(
            Record(Manifest("from-snapshot", Read)), releases, NullLogger.Instance, CancellationToken.None);

        deployment!.Workloads.Should().ContainSingle().Which.Id.Should().Be("from-snapshot");
        await releases.DidNotReceiveWithAnyArgs().ReadManifestJsonAsync(default, default!, default);
    }

    [Fact]
    public async Task The_update_feasibility_gate_falls_back_to_the_installed_versions_release_row_without_a_snapshot()
    {
        var deployment = await WorkloadDeploymentConsent.LoadInstalledDeploymentAsync(
            Record(snapshot: null), Releases(Manifest("from-release", Read)), NullLogger.Instance, CancellationToken.None);

        deployment!.Workloads.Should().ContainSingle().Which.Id.Should().Be("from-release");
    }

    [Fact]
    public async Task The_update_feasibility_gate_has_nothing_to_prove_when_no_manifest_is_readable()
    {
        (await WorkloadDeploymentConsent.LoadInstalledDeploymentAsync(
            Record(snapshot: null), Releases(null), NullLogger.Instance, CancellationToken.None)).Should().BeNull();
    }
}
