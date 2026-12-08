using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginRequestedPermissionsResolverPostgresTests
{
    private const string Type = "acme-foo";
    private const string Read = "devices.read";
    private const string Scenes = "scenes.control";
    private static readonly PluginManifestPermissions DeclaredByCode = new([Read, Scenes], [], [], []);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removed_repository_or_a_fully_yanked_one_leaves_the_narrowed_grant_in_force(bool yankInsteadOfRemove)
    {
        await using var db = TestDbContextFactory.Create(
            nameof(A_removed_repository_or_a_fully_yanked_one_leaves_the_narrowed_grant_in_force) + yankInsteadOfRemove);
        var repositoryId = await SeedInstalledFromRepositoryAsync(db, withSnapshot: true);

        await Withdraw(db, repositoryId, yankInsteadOfRemove);

        await AssertNarrowedAsync(db, repositoryId);
    }

    [Fact]
    public async Task A_record_without_a_snapshot_survives_the_removal_of_its_repository_too()
    {
        await using var db = TestDbContextFactory.Create(
            nameof(A_record_without_a_snapshot_survives_the_removal_of_its_repository_too));
        var repositoryId = await SeedInstalledFromRepositoryAsync(db, withSnapshot: false);

        await Withdraw(db, repositoryId, yank: false);

        await AssertNarrowedAsync(db, repositoryId);
    }

    private static async Task AssertNarrowedAsync(ReeveDbContext db, Guid repositoryId)
    {
        var (resolvedRepository, requested) = await PluginRequestedPermissionsResolver
            .ResolveAsync(db, Type, DeclaredByCode, CancellationToken.None);
        var grant = await db.PluginGrants.AsNoTracking().SingleAsync(g => g.RepositoryId == repositoryId);

        resolvedRepository.Should().Be(repositoryId);
        PluginEffectiveGrant.Resolve(resolvedRepository, requested,
                (grant.GrantedCodes(), grant.GrantedDeviceTypes(), grant.GrantedHosts()))
            .Codes.Should().BeEquivalentTo([Read]);
    }

    private static async Task Withdraw(ReeveDbContext db, Guid repositoryId, bool yank)
    {
        db.ChangeTracker.Clear();
        if (yank)
        {
            foreach (var release in await db.PluginRepositoryReleases.Where(r => r.RepositoryId == repositoryId).ToListAsync())
                release.Update(release.ManifestJson, release.AssetDownloadUrl, release.Sha256, release.ReleasedAtUtc, isYanked: true);
        }
        else
        {
            db.PluginRepositories.Remove(await db.PluginRepositories.SingleAsync(r => r.Id == repositoryId));
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<Guid> SeedInstalledFromRepositoryAsync(ReeveDbContext db, bool withSnapshot)
    {
        var repositoryId = Guid.NewGuid();
        var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            pluginTypeId = Type, version = "1.0.0", displayName = "Acme", dllAssetName = "AcmeFoo.dll", minSdkVersion = DeclaredManifests.MinSdkVersion,
            sha256 = new string('a', 64), permissions = new[] { Read, Scenes }, deviceTypes = Array.Empty<string>(),
        });
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, $"acme/plugin-{repositoryId:N}", "Acme Plugin", null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repositoryId, "1.0.0", DateTimeOffset.UtcNow, manifest,
            "registry.example/acme/plugin:1.0.0", new string('a', 64), isYanked: false, DateTimeOffset.UtcNow));
        var installation = new PluginInstallation(repositoryId, Type, "1.0.0", Guid.Empty, DateTimeOffset.UtcNow);
        if (withSnapshot)
            installation.SetArtifactSnapshot(new string('a', 64), manifest);
        db.PluginInstallations.Add(installation);
        db.PluginGrants.Add(new PluginGrant(repositoryId, Type, [Read], [], [], DateTimeOffset.UtcNow, installedVersion: "1.0.0"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return repositoryId;
    }
}
