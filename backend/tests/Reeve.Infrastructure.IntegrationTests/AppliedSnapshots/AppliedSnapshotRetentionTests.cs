using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Cluster;
using Reeve.Infrastructure.Configuration.Snapshots;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.AppliedSnapshots;

[Collection("InfrastructureIntegration")]
public sealed class AppliedSnapshotRetentionTests : IDisposable
{
    private const string Feature = AppliedSnapshotTestFeature.Key;

    private readonly AppliedSnapshotWorld world = new();
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new(new DateTimeOffset(2026, 11, 12, 8, 0, 0, TimeSpan.Zero));

    public void Dispose() => world.Dispose();

    private AppliedSnapshotStore StoreOn(ReeveDbContext db) => new(db, Substitute.For<IChangeLog>(), time);

    private async Task ActivateAsync(AppliedSnapshotStore store, string name)
    {
        await store.ActivateAsync(await world.CandidateAsync(("Name", name)));
        time.Advance(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task Versions_superseded_more_than_thirty_days_ago_are_deleted_and_the_active_one_never_is()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Versions_superseded_more_than_thirty_days_ago_are_deleted_and_the_active_one_never_is));
        var store = StoreOn(db);
        await ActivateAsync(store, "a");
        await ActivateAsync(store, "b");
        await ActivateAsync(store, "c");
        time.Advance(TimeSpan.FromDays(40));

        var deleted = await AppliedSnapshotRetention.RunOnceAsync(db, time.GetUtcNow(), CancellationToken.None);

        deleted.Should().Be(2);
        (await store.ListVersionsAsync(Feature)).Select(version => version.Version).Should().Equal(3);
        (await store.ReadHeadAsync(Feature))!.ActiveVersion.Should().Be(3);
    }

    [Fact]
    public async Task A_version_superseded_less_than_thirty_days_ago_is_kept()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_version_superseded_less_than_thirty_days_ago_is_kept));
        var store = StoreOn(db);
        await ActivateAsync(store, "a");
        await ActivateAsync(store, "b");
        time.Advance(TimeSpan.FromDays(28));

        var deleted = await AppliedSnapshotRetention.RunOnceAsync(db, time.GetUtcNow(), CancellationToken.None);

        deleted.Should().Be(0);
        (await store.ListVersionsAsync(Feature)).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_active_version_survives_even_when_its_superseded_time_is_old()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(The_active_version_survives_even_when_its_superseded_time_is_old));
        var store = StoreOn(db);
        var a = await world.CandidateAsync(("Name", "a"));
        await store.ActivateAsync(a);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));
        await db.Database.ExecuteSqlAsync($"UPDATE core.applied_snapshot_heads SET active_version = 1 WHERE feature = {Feature}");
        time.Advance(TimeSpan.FromDays(60));

        await AppliedSnapshotRetention.RunOnceAsync(db, time.GetUtcNow(), CancellationToken.None);

        (await store.ListVersionsAsync(Feature)).Select(version => version.Version).Should().Contain(1);
    }

    [Fact]
    public async Task A_version_number_is_not_reused_after_retention()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_version_number_is_not_reused_after_retention));
        var store = StoreOn(db);
        await ActivateAsync(store, "a");
        await ActivateAsync(store, "b");
        time.Advance(TimeSpan.FromDays(40));
        await AppliedSnapshotRetention.RunOnceAsync(db, time.GetUtcNow(), CancellationToken.None);

        var next = await store.ActivateAsync(await world.CandidateAsync(("Name", "c")));

        next.Version.Should().Be(3);
    }

    [Fact]
    public async Task A_version_superseded_exactly_thirty_days_ago_is_kept_and_is_deleted_an_instant_later()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(A_version_superseded_exactly_thirty_days_ago_is_kept_and_is_deleted_an_instant_later));
        var store = StoreOn(db);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "a")));
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));
        var supersededAt = time.GetUtcNow();

        var onTheLine = await AppliedSnapshotRetention.RunOnceAsync(db, supersededAt + AppliedSnapshotRetention.Keep, CancellationToken.None);
        var versionsOnTheLine = (await store.ListVersionsAsync(Feature)).Count;
        var later = await AppliedSnapshotRetention.RunOnceAsync(db, supersededAt + AppliedSnapshotRetention.Keep + TimeSpan.FromSeconds(1), CancellationToken.None);

        onTheLine.Should().Be(0);
        versionsOnTheLine.Should().Be(2);
        later.Should().Be(1);
    }

    [Fact]
    public async Task An_active_version_is_kept_however_old_when_other_features_have_heads_of_their_own()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(An_active_version_is_kept_however_old_when_other_features_have_heads_of_their_own));
        var store = StoreOn(db);
        var first = await world.CandidateAsync(("Name", "a"));
        await store.ActivateAsync(first);
        await store.ActivateAsync(await world.CandidateAsync(("Name", "b")));
        await store.ActivateAsync(new AppliedSnapshotCandidate("feature-other", new string('o', 64), first.SchemaVersion, first.Document));
        await db.Database.ExecuteSqlAsync($"UPDATE core.applied_snapshot_heads SET active_version = 1 WHERE feature = {Feature}");
        time.Advance(TimeSpan.FromDays(60));

        var deleted = await AppliedSnapshotRetention.RunOnceAsync(db, time.GetUtcNow(), CancellationToken.None);

        deleted.Should().Be(0);
        (await store.ListVersionsAsync(Feature)).Select(version => version.Version).Should().Equal(1, 2);
        (await store.ListVersionsAsync("feature-other")).Should().ContainSingle();
    }
}
