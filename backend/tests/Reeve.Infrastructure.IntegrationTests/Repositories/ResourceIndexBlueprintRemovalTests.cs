using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Repositories;

[Collection("InfrastructureIntegration")]
public sealed class ResourceIndexBlueprintRemovalTests
{
    private static readonly Guid AdminId = Guid.NewGuid();

    private sealed class FixedClock : ISystemClock { public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch; }

    private static ResourceIndexMaterializationService Service(ReeveDbContext db) => new(
        db, new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())), new FixedClock(),
        Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
        NullLogger<ResourceIndexMaterializationService>.Instance, Substitute.For<IObjectStorageProvider>());

    private static async Task<(ResourceIndex Index, BlueprintRepository Repo, BlueprintInstallation Installation)> SeedAsync(ReeveDbContext db)
    {
        var installer = Guid.NewGuid();
        db.SeedUser(installer);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Toggle power", null, "{}", null, null, true, installer, DateTimeOffset.UnixEpoch, null);
        await db.SeedWorkflowAsync(workflow);
        var index = new ResourceIndex(Guid.NewGuid(), "Index", "https://gitlab.com/api/v4/projects/acme%2Findex/repository/files/index.json/raw?ref=main",
            "main", priority: 100, credentialId: null, createdByUserId: AdminId, createdAtUtc: DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(index);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "blueprint", "toggle-power", "raw",
            "acme/blueprints", "main", "1.0.0", digest: "sha256:x", yanked: false, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        await Service(db).MaterializeAsync(index, default);
        var repo = await db.BlueprintRepositories.SingleAsync(r => r.OwnerIndexId == index.Id);
        db.BlueprintInstalls.Add(new BlueprintInstall(Guid.NewGuid(), repo.Id, "toggle-power", "1.0.0", DateTimeOffset.UnixEpoch, installer));
        var installation = new BlueprintInstallation(Guid.NewGuid(), workflow.Id, repo.Id, "toggle-power", "1.0.0", null, DateTimeOffset.UnixEpoch, installer);
        db.BlueprintInstallations.Add(installation);
        await db.SaveChangesAsync();
        return (index, repo, installation);
    }

    private static async Task ShouldBeGoneButKeepInstallationAsync(ReeveDbContext db, BlueprintRepository repo, BlueprintInstallation installation)
    {
        (await db.BlueprintRepositories.AsNoTracking().AnyAsync(r => r.Id == repo.Id)).Should().BeFalse();
        (await db.BlueprintInstalls.AsNoTracking().AnyAsync(i => i.RepositoryId == repo.Id)).Should().BeFalse();
        (await db.BlueprintInstallations.AsNoTracking().AnyAsync(i => i.Id == installation.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task An_index_that_stops_listing_a_blueprint_repository_removes_it_and_keeps_its_installations()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(An_index_that_stops_listing_a_blueprint_repository_removes_it_and_keeps_its_installations)}-{Guid.NewGuid():N}");
        var (index, repo, installation) = await SeedAsync(db);
        db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.Where(e => e.IndexId == index.Id).ToListAsync());
        await db.SaveChangesAsync();

        await Service(db).MaterializeAsync(index, default);

        await ShouldBeGoneButKeepInstallationAsync(db, repo, installation);
    }

    [Fact]
    public async Task Removing_an_index_removes_its_blueprint_repository_and_keeps_its_installations()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Removing_an_index_removes_its_blueprint_repository_and_keeps_its_installations)}-{Guid.NewGuid():N}");
        var (index, repo, installation) = await SeedAsync(db);

        await Service(db).RemoveAllForIndexAsync(index.Id, default);

        await ShouldBeGoneButKeepInstallationAsync(db, repo, installation);
    }

    [Fact]
    public async Task A_withdrawal_without_a_source_keeps_the_blueprint_repository_the_index_created()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_withdrawal_without_a_source_keeps_the_blueprint_repository_the_index_created)}-{Guid.NewGuid():N}");
        var (index, repo, _) = await SeedAsync(db);
        db.BlueprintCacheEntries.Add(new BlueprintCacheEntry(Guid.NewGuid(), repo.Id, "toggle-power", "1.0.0", "sha256:x", false, DateTimeOffset.UnixEpoch));
        db.ResourceIndexEntries.RemoveRange(await db.ResourceIndexEntries.Where(e => e.IndexId == index.Id).ToListAsync());
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "blueprint", "toggle-power", null,
            null, null, null, digest: null, yanked: true, reason: null, fetchedAtUtc: DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        var result = await Service(db).MaterializeAsync(index, default);

        (await db.BlueprintRepositories.AsNoTracking().AnyAsync(r => r.Id == repo.Id && r.OwnerIndexId == index.Id)).Should().BeTrue();
        result.BlueprintRepoIds.Should().Contain(repo.Id);
    }
}
