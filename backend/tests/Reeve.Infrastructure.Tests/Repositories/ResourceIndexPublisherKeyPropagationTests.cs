using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ResourceIndexPublisherKeyPropagationTests : IDisposable
{
    private const string IndexKey = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";
    private const string OperatorKey = "kR5nJ0nXqCPmL8vQ3sT7yW1zA4bE6gH9jK2mN5pR8uY=";
    private const string Slug = "ghcr.io/reeve-iot/reeve-plugin-matter";

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private readonly ReeveDbContext db;
    private readonly Guid adminId = Guid.NewGuid();

    public ResourceIndexPublisherKeyPropagationTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
    }

    public void Dispose() => db.Dispose();

    private ResourceIndexMaterializationService Service() => new(
        db,
        new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())),
        new FixedClock(DateTimeOffset.UnixEpoch),
        NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
        NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));

    private async Task<ResourceIndex> SeedIndexAsync(string? publisherKey, string? signedBy = "reeve")
    {
        var index = new ResourceIndex(Guid.NewGuid(), "Reeve Official Index",
            "https://raw.githubusercontent.com/reeve-iot/reeve-index/main/index.json", "main", 100, null, adminId, DateTimeOffset.UnixEpoch);
        index.SetPublisherKey(publisherKey, signedBy);
        db.ResourceIndexes.Add(index);
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(Guid.NewGuid(), index.Id, "plugin", "matter",
            "oci", null, $"{Slug}:1.0.4", "1.0.4", "sha256:x", false, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        return index;
    }

    private PluginRepository SeedStandaloneRepo(string? pinnedKey)
    {
        var repo = new PluginRepository(Guid.NewGuid(), Slug, "Matter", null, true,
            PluginRepositoryProvider.Oci, adminId, DateTimeOffset.UnixEpoch);
        if (pinnedKey != null) repo.SetSigningKey(pinnedKey, "operator");
        db.PluginRepositories.Add(repo);
        return repo;
    }

    private async Task<PluginRepository> ReloadRepoAsync()
        => await db.PluginRepositories.AsNoTracking().SingleAsync(r => r.Slug == Slug);

    [Fact]
    public async Task A_sync_never_touches_a_key_the_operator_pinned()
    {
        var index = await SeedIndexAsync(IndexKey);
        SeedStandaloneRepo(pinnedKey: OperatorKey);
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.PublicKeyEd25519.Should().Be(OperatorKey,
            "the operator's pinned key is the anchor of the trust model — a sync must never rewrite it");
        repo.SignedByIdentifier.Should().Be("operator");
        repo.ProposedPublicKeyEd25519.Should().Be(IndexKey, "the index's offer is recorded separately");
        repo.SigningKeyState.Should().Be(PluginSigningKeyState.RotationProposed,
            "a differing offer is a rotation the operator must decide on, not something to apply");
    }

    [Fact]
    public async Task A_repository_the_index_creates_carries_the_proposal()
    {
        var index = await SeedIndexAsync(IndexKey);

        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.PublicKeyEd25519.Should().BeNull("nothing is verified until the operator pins the key");
        repo.ProposedPublicKeyEd25519.Should().Be(IndexKey);
        repo.ProposedSignedByIdentifier.Should().Be("reeve");
        repo.ProposedByIndexId.Should().Be(index.Id);
        repo.ProposedAtUtc.Should().Be(DateTimeOffset.UnixEpoch);
        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Proposed);
    }

    [Fact]
    public async Task A_repository_the_index_adopts_carries_the_proposal()
    {
        var index = await SeedIndexAsync(IndexKey);
        SeedStandaloneRepo(pinnedKey: null);
        await db.SaveChangesAsync();

        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.OwnerIndexAdopted.Should().BeTrue();
        repo.ProposedPublicKeyEd25519.Should().Be(IndexKey);
        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Proposed);
    }

    [Fact]
    public async Task A_repository_the_index_already_owns_has_its_proposal_refreshed()
    {
        var index = await SeedIndexAsync(IndexKey);
        await Service().MaterializeAsync(index, default);

        index.SetPublisherKey(OperatorKey, "reeve-next");
        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.ProposedPublicKeyEd25519.Should().Be(OperatorKey);
        repo.ProposedSignedByIdentifier.Should().Be("reeve-next");
    }

    [Fact]
    public async Task An_index_declaring_no_publisher_proposes_nothing()
    {
        var index = await SeedIndexAsync(publisherKey: null);

        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.ProposedPublicKeyEd25519.Should().BeNull();
        repo.SigningKeyState.Should().Be(PluginSigningKeyState.NotConfigured,
            "an index predating the publisher block must behave exactly as before");
    }

    [Fact]
    public async Task Withdrawing_the_publisher_clears_the_proposal_but_keeps_the_pinned_key()
    {
        var index = await SeedIndexAsync(IndexKey);
        await Service().MaterializeAsync(index, default);
        var created = await db.PluginRepositories.SingleAsync(r => r.Slug == Slug);
        created.SetSigningKey(IndexKey, "reeve");
        await db.SaveChangesAsync();

        index.SetPublisherKey(null, null);
        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.ProposedPublicKeyEd25519.Should().BeNull("a withdrawn offer must stop being advertised");
        repo.PublicKeyEd25519.Should().Be(IndexKey,
            "withdrawing an offer must not silently disable verification the operator switched on");
        repo.SigningKeyState.Should().Be(PluginSigningKeyState.Pinned);
    }

    [Fact]
    public async Task Releasing_an_adopted_repository_clears_the_proposal_and_keeps_the_pinned_key()
    {
        var index = await SeedIndexAsync(IndexKey);
        SeedStandaloneRepo(pinnedKey: OperatorKey);
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);

        db.ResourceIndexEntries.RemoveRange(db.ResourceIndexEntries.Where(e => e.IndexId == index.Id));
        await db.SaveChangesAsync();
        await Service().MaterializeAsync(index, default);

        var repo = await ReloadRepoAsync();
        repo.OwnerIndexId.Should().BeNull("an adopted row is released back to standalone");
        repo.ProposedPublicKeyEd25519.Should().BeNull(
            "an index that no longer manages the repo has no standing to propose a key for it");
        repo.PublicKeyEd25519.Should().Be(OperatorKey, "the operator's key survives the handover back");
    }

    [Fact]
    public async Task A_repository_owned_by_a_different_index_is_left_alone()
    {
        var otherIndex = new ResourceIndex(Guid.NewGuid(), "Other", "https://other.example/index.json",
            "main", 1, null, adminId, DateTimeOffset.UnixEpoch);
        db.ResourceIndexes.Add(otherIndex);
        var repo = SeedStandaloneRepo(pinnedKey: null);
        repo.SetOwnerIndex(otherIndex.Id);
        await db.SaveChangesAsync();

        var index = await SeedIndexAsync(IndexKey);
        await Service().MaterializeAsync(index, default);

        var reloaded = await ReloadRepoAsync();
        reloaded.OwnerIndexId.Should().Be(otherIndex.Id);
        reloaded.ProposedPublicKeyEd25519.Should().BeNull(
            "an index must not propose keys into another index's repositories");
    }
}
