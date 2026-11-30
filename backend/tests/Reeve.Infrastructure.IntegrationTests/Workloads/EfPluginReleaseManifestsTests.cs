using System.Text.Json.Nodes;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class EfPluginReleaseManifestsTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_manifest_of_the_exact_repository_and_version_is_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = SeedRepository(db);
        var siblingId = SeedRepository(db);
        SeedRelease(db, repositoryId, "2.0.0", """{"version":"2.0.0","mark":"wanted"}""");
        SeedRelease(db, repositoryId, "2.0.1", """{"version":"2.0.1"}""");
        SeedRelease(db, siblingId, "2.0.0", """{"version":"2.0.0","mark":"sibling"}""");
        await db.SaveChangesAsync();

        var json = await new EfPluginReleaseManifests(db).ReadManifestJsonAsync(repositoryId, "2.0.0", CancellationToken.None);

        JsonNode.Parse(json!)!["mark"]!.GetValue<string>().Should().Be("wanted");
    }

    [Fact]
    public async Task A_version_the_repository_has_no_row_for_reads_as_null()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var repositoryId = SeedRepository(db);
        SeedRelease(db, repositoryId, "2.0.0+build.7", """{"version":"2.0.0+build.7"}""");
        await db.SaveChangesAsync();

        var manifests = new EfPluginReleaseManifests(db);

        (await manifests.ReadManifestJsonAsync(repositoryId, "2.0.0", CancellationToken.None)).Should().BeNull();
        (await manifests.ReadManifestJsonAsync(Guid.NewGuid(), "2.0.0+build.7", CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task An_empty_release_table_reads_as_null()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        (await new EfPluginReleaseManifests(db).ReadManifestJsonAsync(Guid.NewGuid(), "1.0.0", CancellationToken.None))
            .Should().BeNull();
    }

    private static Guid SeedRepository(ReeveDbContext db)
    {
        var id = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            id, $"repo-{id:N}", "Repository", null, true, PluginRepositoryProvider.GitHub, Guid.NewGuid(), Now));
        return id;
    }

    private static void SeedRelease(ReeveDbContext db, Guid repositoryId, string version, string manifestJson) =>
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, version, Now, manifestJson,
            assetDownloadUrl: "https://example.invalid/asset.zip",
            sha256: new string('a', 64),
            isYanked: false,
            createdAtUtc: Now));
}
