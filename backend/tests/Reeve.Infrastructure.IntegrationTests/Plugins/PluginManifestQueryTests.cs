using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginManifestQueryTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private const string DummySha256 = "0000000000000000000000000000000000000000000000000000000000000000";

    [Fact]
    public async Task JsonContains_matches_top_level_pluginTypeId_without_jsonb_like_error()
    {
        var db = TestDbContextFactory.Create(nameof(JsonContains_matches_top_level_pluginTypeId_without_jsonb_like_error));
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "acme-repo", "Acme Repo", null, true,
            PluginRepositoryProvider.GitHub, Guid.NewGuid(), Now));

        var match = AddRelease(db, repositoryId, "1.0.0",
            """{"pluginTypeId":"acme.light","minBackendVersion":"1.0.0"}""");
        AddRelease(db, repositoryId, "2.0.0",
            """{"pluginTypeId":"acme.other"}""");
        AddRelease(db, repositoryId, "3.0.0",
            """{"pluginTypeId":"other","child":{"pluginTypeId":"acme.light"}}""");
        await db.SaveChangesAsync();

        var probe = JsonSerializer.Serialize(new { pluginTypeId = "acme.light" });

        var matchedIds = await db.PluginRepositoryReleases
            .Where(r => EF.Functions.JsonContains(r.ManifestJson, probe))
            .Select(r => r.Id)
            .ToListAsync();

        matchedIds.Should().ContainSingle()
            .Which.Should().Be(match.Id, "only the release whose top-level pluginTypeId equals the probe should match");
    }

    [Fact]
    public async Task JsonContains_returns_empty_when_no_manifest_declares_the_plugin_type()
    {
        var db = TestDbContextFactory.Create(nameof(JsonContains_returns_empty_when_no_manifest_declares_the_plugin_type));
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, "acme-repo", "Acme Repo", null, true,
            PluginRepositoryProvider.GitHub, Guid.NewGuid(), Now));
        AddRelease(db, repositoryId, "1.0.0", """{"pluginTypeId":"acme.light"}""");
        await db.SaveChangesAsync();

        var probe = JsonSerializer.Serialize(new { pluginTypeId = "does.not.exist" });

        var matchedIds = await db.PluginRepositoryReleases
            .Where(r => EF.Functions.JsonContains(r.ManifestJson, probe))
            .Select(r => r.Id)
            .ToListAsync();

        matchedIds.Should().BeEmpty();
    }

    private static PluginRepositoryRelease AddRelease(
        Reeve.Infrastructure.Persistence.ReeveDbContext db, Guid repositoryId, string version, string manifestJson)
    {
        var release = new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, version, Now, manifestJson,
            assetDownloadUrl: $"https://example.invalid/{version}.zip",
            sha256: DummySha256, isYanked: false, createdAtUtc: Now);
        db.PluginRepositoryReleases.Add(release);
        return release;
    }
}
