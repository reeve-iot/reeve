using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InstalledPluginFilesSignatureReleaseSelectionTests
{
    private static readonly Guid RepositoryId = Guid.Parse("75fb0bb0-d3ef-4c98-b2d9-f99e67e6e075");

    private static PluginRepositoryRelease Release(string version) => new(
        id: Guid.NewGuid(),
        repositoryId: RepositoryId,
        version: version,
        releasedAtUtc: DateTimeOffset.UnixEpoch,
        manifestJson: $$"""{"pluginTypeId": "matter", "version": "{{version}}"}""",
        assetDownloadUrl: $"https://example.invalid/matter-{version}.zip",
        sha256: new string('0', 64),
        isYanked: false,
        createdAtUtc: DateTimeOffset.UnixEpoch);

    [Fact]
    public void Picks_the_installed_version_even_when_a_newer_release_exists()
    {
        var releases = new List<PluginRepositoryRelease> { Release("2.11.7"), Release("2.11.8"), Release("2.12.0") };

        var picked = InstalledPluginFiles.PickReleaseForInstalledVersion(releases, "2.11.8");

        picked.Should().NotBeNull();
        picked!.Version.Should().Be("2.11.8", "the DLL on disk is 2.11.8; 2.12.0's signature covers a different build");
    }

    [Fact]
    public void Picks_the_installed_version_even_when_it_is_not_the_newest_by_a_wide_margin()
    {
        var releases = new List<PluginRepositoryRelease> { Release("2.8.0"), Release("2.11.8"), Release("2.12.0"), Release("3.0.0") };

        InstalledPluginFiles.PickReleaseForInstalledVersion(releases, "2.8.0")!.Version.Should().Be("2.8.0");
    }

    [Fact]
    public void Falls_back_to_the_latest_release_when_the_installed_version_is_unknown()
    {
        var releases = new List<PluginRepositoryRelease> { Release("2.11.8"), Release("2.12.0") };

        InstalledPluginFiles.PickReleaseForInstalledVersion(releases, null)!.Version.Should().Be("2.12.0");
        InstalledPluginFiles.PickReleaseForInstalledVersion(releases, "")!.Version.Should().Be("2.12.0");
        InstalledPluginFiles.PickReleaseForInstalledVersion(releases, "   ")!.Version.Should().Be("2.12.0");
    }

    [Fact]
    public void Falls_back_to_the_latest_release_when_the_installed_version_is_absent_from_the_index()
    {
        var releases = new List<PluginRepositoryRelease> { Release("2.11.8"), Release("2.12.0") };

        InstalledPluginFiles.PickReleaseForInstalledVersion(releases, "9.9.9")!.Version.Should().Be("2.12.0");
    }

    [Fact]
    public void Returns_null_when_there_are_no_candidate_releases()
    {
        InstalledPluginFiles.PickReleaseForInstalledVersion(new List<PluginRepositoryRelease>(), "2.11.8").Should().BeNull();
        InstalledPluginFiles.PickReleaseForInstalledVersion(new List<PluginRepositoryRelease>(), null).Should().BeNull();
    }

    [Fact]
    public void Version_match_is_case_insensitive()
    {
        var releases = new List<PluginRepositoryRelease> { Release("1.0.0-Beta"), Release("2.0.0") };

        InstalledPluginFiles.PickReleaseForInstalledVersion(releases, "1.0.0-beta")!.Version.Should().Be("1.0.0-Beta");
    }
}
