using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRequestedPermissionsResolverInstalledTests
{
    private const string Type = "acme-foo";
    private const string Read = "devices.read";
    private const string Scenes = "scenes.control";
    private static readonly Guid Repository = Guid.NewGuid();

    private static readonly PluginManifestPermissions DeclaredByCode = new([Read, Scenes], [], [], []);

    private static string Manifest(params string[] permissions) => System.Text.Json.JsonSerializer.Serialize(new
    {
        pluginTypeId = Type, version = "1.0.0", displayName = "Acme", dllAssetName = "AcmeFoo.dll",
        sha256 = new string('a', 64), permissions, deviceTypes = Array.Empty<string>(),
    });

    private static PluginInstallation Installed(string? snapshotManifest)
    {
        var installation = new PluginInstallation(Repository, Type, "1.0.0", Guid.Empty, DateTimeOffset.UnixEpoch);
        if (snapshotManifest is not null)
            installation.SetArtifactSnapshot(new string('a', 64), snapshotManifest);
        return installation;
    }

    private static PluginEffectiveGrant RunsWith(
        (Guid RepositoryId, PluginManifestPermissions Requested) identity, params string[] granted) =>
        PluginEffectiveGrant.Resolve(identity.RepositoryId, identity.Requested,
            (granted, Array.Empty<string>(), Array.Empty<string>()));

    [Fact]
    public void An_installed_plugin_whose_release_rows_are_gone_runs_with_the_narrowed_grant_only()
    {
        var identity = PluginRequestedPermissionsResolver.OfInstallation(
            Installed(Manifest(Read, Scenes)), releaseManifestJson: null, DeclaredByCode);

        identity.RepositoryId.Should().Be(Repository, "a recorded installation is never the bundled sentinel");
        RunsWith(identity, Read).Codes.Should().BeEquivalentTo([Read]);
    }

    [Fact]
    public void An_installed_plugin_with_no_grant_row_at_all_runs_with_nothing()
    {
        var identity = PluginRequestedPermissionsResolver.OfInstallation(
            Installed(Manifest(Read, Scenes)), releaseManifestJson: null, DeclaredByCode);

        PluginEffectiveGrant.Resolve(identity.RepositoryId, identity.Requested, stored: null)
            .Codes.Should().BeEmpty();
    }

    [Fact]
    public void A_record_without_a_snapshot_reads_its_own_release_row_even_when_that_release_is_yanked()
    {
        var identity = PluginRequestedPermissionsResolver.OfInstallation(
            Installed(snapshotManifest: null), releaseManifestJson: Manifest(Read), DeclaredByCode);

        identity.RepositoryId.Should().Be(Repository);
        identity.Requested.Codes.Should().BeEquivalentTo([Read], "the installed version's manifest, not the factory's wider set");
        RunsWith(identity, Read, Scenes).Codes.Should().BeEquivalentTo([Read]);
    }

    [Fact]
    public void The_snapshot_outranks_a_release_row_that_has_since_been_re_synced_wider()
    {
        var identity = PluginRequestedPermissionsResolver.OfInstallation(
            Installed(Manifest(Read)), releaseManifestJson: Manifest(Read, Scenes), DeclaredByCode);

        identity.Requested.Codes.Should().BeEquivalentTo([Read]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{ not json")]
    public void A_record_with_no_readable_manifest_is_still_the_installations_not_a_bundled_one(string? release)
    {
        var identity = PluginRequestedPermissionsResolver.OfInstallation(Installed(null), release, DeclaredByCode);

        identity.RepositoryId.Should().Be(Repository);
        RunsWith(identity, Read).Codes.Should().BeEquivalentTo([Read], "the stored grant still clamps what the factory declares");
    }
}
