using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Live;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolStateLoadTests
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static async Task<PluginConfig> LoadAsync(ReeveDbContext source, PluginConfig? previous)
    {
        await using var pass = await SnapshotPass.BeginAsync(source);
        return PluginConfigGroup.Build(await PluginConfigGroup.LoadAsync(pass.Read, CancellationToken.None), previous);
    }

    [Fact]
    public async Task The_state_holds_the_id_and_the_token_hash_of_every_pool_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_state_holds_the_id_and_the_token_hash_of_every_pool_row));
        db.Add(new PluginPool("edge", "Edge", "hash-edge", Moment));
        db.Add(new PluginPool("garage", "Garage", "hash-garage", Moment));
        await db.SaveChangesAsync();

        var state = await LoadAsync(db, null);

        state.Pools.TokenHashes.Should().BeEquivalentTo(new Dictionary<string, string> { ["edge"] = "hash-edge", ["garage"] = "hash-garage" });
    }

    [Fact]
    public async Task A_database_without_pool_rows_gives_an_empty_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_database_without_pool_rows_gives_an_empty_state));

        var state = await LoadAsync(db, null);

        state.Pools.TokenHashes.Should().BeEmpty();
    }

    [Fact]
    public async Task Equal_rows_return_the_previous_state_object()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Equal_rows_return_the_previous_state_object));
        db.Add(new PluginPool("edge", "Edge", "hash-edge", Moment));
        await db.SaveChangesAsync();
        var first = await LoadAsync(db, null);

        var second = await LoadAsync(db, first);

        second.Pools.Should().BeSameAs(first.Pools);
    }

    [Fact]
    public async Task A_replaced_hash_and_a_removed_row_are_in_the_next_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_replaced_hash_and_a_removed_row_are_in_the_next_state));
        var edge = new PluginPool("edge", "Edge", "hash-edge", Moment);
        var garage = new PluginPool("garage", "Garage", "hash-garage", Moment);
        db.Add(edge);
        db.Add(garage);
        await db.SaveChangesAsync();
        var first = await LoadAsync(db, null);

        edge.ReplaceTokenHash("hash-rotated");
        db.Remove(garage);
        await db.SaveChangesAsync();
        var second = await LoadAsync(db, first);

        second.Pools.Should().NotBeSameAs(first.Pools);
        second.Pools.TokenHashes.Should().BeEquivalentTo(new Dictionary<string, string> { ["edge"] = "hash-rotated" });
    }
}
