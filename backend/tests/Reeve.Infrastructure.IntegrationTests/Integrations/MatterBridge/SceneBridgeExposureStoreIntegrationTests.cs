using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Scenes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Integrations.MatterBridge;

[Collection("InfrastructureIntegration")]
public sealed class SceneBridgeExposureStoreIntegrationTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(ReeveDbContext Db, Guid SceneId, string Database)> SeedSceneAsync()
    {
        var database = $"scene_bridge_exposure_{Guid.NewGuid():N}";
        var db = await TestDbContextFactory.CreateAsync(database);
        var user = new User(Guid.NewGuid(), "owner", "Owner", "owner@example.com", UserStatus.Active, false);
        db.Users.Add(user);
        var scene = new Scene(Guid.NewGuid(), "Movie Night", null, null, null, true, user.Id, At);
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        return (db, scene.Id, database);
    }

    private static async Task<bool?> ReadFlagAsync(ReeveDbContext db, Guid sceneId) =>
        (await db.SceneBridgeExposures.AsNoTracking().SingleOrDefaultAsync(e => e.SceneId == sceneId))?.IsExposed;

    [Fact]
    public async Task Upsert_inserts_then_updates_one_row_and_is_idempotent()
    {
        var (db, sceneId, _) = await SeedSceneAsync();
        await using var dbScope = db;

        await SceneBridgeExposureStore.UpsertAsync(db, sceneId, true, CancellationToken.None);
        await SceneBridgeExposureStore.UpsertAsync(db, sceneId, true, CancellationToken.None);
        (await ReadFlagAsync(db, sceneId)).Should().BeTrue();

        await SceneBridgeExposureStore.UpsertAsync(db, sceneId, false, CancellationToken.None);
        (await ReadFlagAsync(db, sceneId)).Should().BeFalse();
        (await db.SceneBridgeExposures.AsNoTracking().CountAsync(e => e.SceneId == sceneId)).Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_first_writes_for_one_scene_both_succeed_and_leave_one_row()
    {
        var (db, sceneId, database) = await SeedSceneAsync();
        await using var dbScope = db;
        await using var other = await TestDbContextFactory.CreateAsync(database, ensureFresh: false);

        await Task.WhenAll(
            Task.Run(() => SceneBridgeExposureStore.UpsertAsync(db, sceneId, true, CancellationToken.None)),
            Task.Run(() => SceneBridgeExposureStore.UpsertAsync(other, sceneId, true, CancellationToken.None)));

        (await db.SceneBridgeExposures.AsNoTracking().CountAsync(e => e.SceneId == sceneId)).Should().Be(1);
        (await ReadFlagAsync(db, sceneId)).Should().BeTrue();
    }

    [Fact]
    public async Task Deleting_the_scene_deletes_its_export_row()
    {
        var (db, sceneId, _) = await SeedSceneAsync();
        await using var dbScope = db;
        await SceneBridgeExposureStore.UpsertAsync(db, sceneId, true, CancellationToken.None);

        await db.Scenes.Where(s => s.Id == sceneId).ExecuteDeleteAsync();

        (await ReadFlagAsync(db, sceneId)).Should().BeNull();
    }

    [Fact]
    public async Task Upsert_for_a_scene_that_does_not_exist_is_not_found()
    {
        var (db, _, _) = await SeedSceneAsync();
        await using var dbScope = db;

        await FluentActions.Awaiting(() => SceneBridgeExposureStore.UpsertAsync(db, Guid.NewGuid(), true, CancellationToken.None))
            .Should().ThrowAsync<SceneNotFoundException>();
    }
}
