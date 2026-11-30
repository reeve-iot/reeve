using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class MarketplaceIndexPrecedenceTests : IDisposable
{
    private readonly ReeveDbContext db;

    public MarketplaceIndexPrecedenceTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private async Task<ResourceIndex> AddIndexAsync(string name, int priority, bool enabled = true)
    {
        var index = new ResourceIndex(Guid.NewGuid(), name, $"https://gitlab.com/{name}/raw/master/index.json", "master", priority, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        if (!enabled) index.UpdateSettings(name, priority, null, enabled: false);
        db.ResourceIndexes.Add(index);
        await db.SaveChangesAsync();
        return index;
    }

    private async Task AddEntryAsync(Guid indexId, string type, string id, string version, bool yanked = false)
    {
        db.ResourceIndexEntries.Add(new ResourceIndexEntry(
            Guid.NewGuid(), indexId, type, id, "gitlab", "acme/repo", "master", version, null, yanked, null, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Standalone_only_resource_keeps_standalone_origin()
    {
        var result = await MarketplaceIndexPrecedence.ResolveAsync(
            db, new IndexesConfigFromRows(db), "plugin", [("acme/foo", "1.0.0")], CancellationToken.None);

        result["acme/foo"].Origin.Should().Be("standalone");
        result["acme/foo"].Yanked.Should().BeFalse();
        result["acme/foo"].FromIndex.Should().BeFalse();
    }

    [Fact]
    public async Task Index_entry_wins_over_standalone_of_same_resource()
    {
        var index = await AddIndexAsync("Acme", priority: 10);
        await AddEntryAsync(index.Id, "plugin", "acme/foo", "2.0.0");

        var result = await MarketplaceIndexPrecedence.ResolveAsync(
            db, new IndexesConfigFromRows(db), "plugin", [("acme/foo", "1.0.0")], CancellationToken.None);

        result["acme/foo"].Origin.Should().Be("index:Acme");
        result["acme/foo"].FromIndex.Should().BeTrue();
    }

    [Fact]
    public async Task Yanked_index_winner_is_surfaced()
    {
        var index = await AddIndexAsync("Acme", priority: 10);
        await AddEntryAsync(index.Id, "widget", "clock", "3.0.0", yanked: true);

        var result = await MarketplaceIndexPrecedence.ResolveAsync(
            db, new IndexesConfigFromRows(db), "widget", [("clock", "2.0.0")], CancellationToken.None);

        result["clock"].FromIndex.Should().BeTrue();
        result["clock"].Yanked.Should().BeTrue();
    }

    [Fact]
    public async Task Higher_priority_index_wins_between_indexes()
    {
        var low = await AddIndexAsync("Low", priority: 1);
        var high = await AddIndexAsync("High", priority: 99);
        await AddEntryAsync(low.Id, "blueprint", "lights", "1.0.0");
        await AddEntryAsync(high.Id, "blueprint", "lights", "1.5.0");

        var result = await MarketplaceIndexPrecedence.ResolveAsync(
            db, new IndexesConfigFromRows(db), "blueprint", [("lights", "0.9.0")], CancellationToken.None);

        result["lights"].Origin.Should().Be("index:High");
    }

    [Fact]
    public async Task Disabled_index_is_ignored()
    {
        var index = await AddIndexAsync("Disabled", priority: 10, enabled: false);
        await AddEntryAsync(index.Id, "plugin", "acme/foo", "2.0.0");

        var result = await MarketplaceIndexPrecedence.ResolveAsync(
            db, new IndexesConfigFromRows(db), "plugin", [("acme/foo", "1.0.0")], CancellationToken.None);

        result["acme/foo"].Origin.Should().Be("standalone");
    }
}
