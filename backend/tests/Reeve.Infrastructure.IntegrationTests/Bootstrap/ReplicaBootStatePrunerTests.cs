using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Bootstrap;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Bootstrap;

[Collection("InfrastructureIntegration")]
public sealed class ReplicaBootStatePrunerTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    private static async Task EnsureTableAsync(ReeveDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(ReeveDatabaseInitializer.ReplicaBootStateTableSql);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM bootstrap.replica_boot_state");
    }

    private static async Task SeedAsync(ReeveDbContext db, string id, DateTimeOffset bootedAt, DateTimeOffset? seenLiveAt = null)
    {
        await db.Database.ExecuteSqlRawAsync(
            """INSERT INTO bootstrap.replica_boot_state ("ReplicaId", "ConsecutiveFailures", "LastSuccessfulBootUtc") VALUES ({0}, 0, {1})""", id, bootedAt);
        if (seenLiveAt is { } seen)
            await db.Database.ExecuteSqlRawAsync(
                """UPDATE bootstrap.replica_boot_state SET "LastSeenLiveUtc" = {0} WHERE "ReplicaId" = {1}""", seen, id);
    }

    private static (ReplicaBootStateStore Store, ServiceProvider Provider) StoreOver(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var provider = services.BuildServiceProvider();
        return (new ReplicaBootStateStore(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ReplicaBootStateStore>.Instance), provider);
    }

    private static ReplicaBootStatePruner PrunerOver(IReplicaBootStateStore store)
    {
        var roster = Substitute.For<IReplicaRosterReader>();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(ReplicaRoster.Compose("self", true, [], [], new Dictionary<string, ReplicaStatusReport>(), Now, TimeSpan.FromHours(24))));
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        return new ReplicaBootStatePruner(store, roster, clock, NullLogger<ReplicaBootStatePruner>.Instance);
    }

    [Fact]
    public async Task A_row_unseen_for_longer_than_the_retention_is_deleted_and_a_recently_seen_one_is_kept()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await EnsureTableAsync(db);
        await SeedAsync(db, "gone", Now.AddDays(-99), Now.AddDays(-8));
        await SeedAsync(db, "seen-recently", Now.AddDays(-99), Now.AddDays(-6));
        var (store, provider) = StoreOver(db);
        await using var _ = provider;

        var pruned = await PrunerOver(store).PruneAsync(Retention, CancellationToken.None);

        pruned.Should().Be(1);
        (await store.ReadAllAsync()).Select(row => row.ReplicaId).Should().Equal("seen-recently");
    }

    [Fact]
    public async Task A_row_stamped_live_after_it_was_read_is_kept()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await EnsureTableAsync(db);
        await SeedAsync(db, "restarted", Now.AddDays(-99), Now.AddDays(-9));
        var (store, provider) = StoreOver(db);
        await using var _ = provider;
        var observed = (await store.ReadAllAsync()).Single();
        await store.MarkSeenLiveAsync(["restarted"], Now);

        (await store.RemoveIfUnchangedAsync(observed)).Should().BeFalse();

        (await store.ReadAllAsync()).Should().ContainSingle(row => row.ReplicaId == "restarted");
    }

    [Fact]
    public async Task Marking_replicas_live_updates_only_the_listed_existing_rows_and_never_moves_a_time_back()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await EnsureTableAsync(db);
        await SeedAsync(db, "listed", Now.AddDays(-99), Now.AddDays(-1));
        await SeedAsync(db, "listed-ahead", Now.AddDays(-99), Now.AddHours(1));
        await SeedAsync(db, "unlisted", Now.AddDays(-99));
        var (store, provider) = StoreOver(db);
        await using var _ = provider;

        await store.MarkSeenLiveAsync(["listed", "listed-ahead", "no-row"], Now);

        var rows = (await store.ReadAllAsync()).ToDictionary(row => row.ReplicaId);
        rows.Keys.Should().BeEquivalentTo("listed", "listed-ahead", "unlisted");
        rows["listed"].LastSeenLiveUtc.Should().Be(Now);
        rows["listed-ahead"].LastSeenLiveUtc.Should().Be(Now.AddHours(1));
        rows["unlisted"].LastSeenLiveUtc.Should().BeNull();
    }
}
