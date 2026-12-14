using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Cluster;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Cluster;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Pools;

[Collection("InfrastructureIntegration")]
public sealed class PluginPoolStateReconcilerTests
{
    private static readonly DateTimeOffset Moment = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private static async Task<PluginPoolState> ReconcileAsync(ReeveDbContext source, PluginPoolState? previous)
    {
        await using var connection = new NpgsqlConnection(source.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await using var services = ReconcileTestServices.Create();
        var contexts = new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);
        var context = new ReconcileContext(
            PluginPoolState.AggregateType, 0, 1, 1, previous is null, null, previous, transaction, _ => throw new NotSupportedException());
        var result = await new PluginPoolStateReconciler(contexts, services).ReconcileAsync(context, CancellationToken.None);
        return (PluginPoolState)result.State;
    }

    [Fact]
    public async Task The_state_holds_the_id_and_the_token_hash_of_every_pool_row()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_state_holds_the_id_and_the_token_hash_of_every_pool_row));
        db.Add(new PluginPool("edge", "Edge", "hash-edge", Moment));
        db.Add(new PluginPool("garage", "Garage", "hash-garage", Moment));
        await db.SaveChangesAsync();

        var state = await ReconcileAsync(db, null);

        state.TokenHashes.Should().BeEquivalentTo(new Dictionary<string, string> { ["edge"] = "hash-edge", ["garage"] = "hash-garage" });
    }

    [Fact]
    public async Task A_database_without_pool_rows_gives_an_empty_state()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_database_without_pool_rows_gives_an_empty_state));

        var state = await ReconcileAsync(db, null);

        state.TokenHashes.Should().BeEmpty();
    }

    [Fact]
    public async Task Equal_rows_return_the_previous_state_object()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Equal_rows_return_the_previous_state_object));
        db.Add(new PluginPool("edge", "Edge", "hash-edge", Moment));
        await db.SaveChangesAsync();
        var first = await ReconcileAsync(db, null);

        var second = await ReconcileAsync(db, first);

        second.Should().BeSameAs(first);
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
        var first = await ReconcileAsync(db, null);

        edge.ReplaceTokenHash("hash-rotated");
        db.Remove(garage);
        await db.SaveChangesAsync();
        var second = await ReconcileAsync(db, first);

        second.Should().NotBeSameAs(first);
        second.TokenHashes.Should().BeEquivalentTo(new Dictionary<string, string> { ["edge"] = "hash-rotated" });
    }
}
