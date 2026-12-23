using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneAccessAuthorizationServiceTests
{
    private readonly ISystemClock _clock = Substitute.For<ISystemClock>();

    public SceneAccessAuthorizationServiceTests()
    {
        _clock.UtcNow.Returns(DateTimeOffset.UtcNow);
    }

    private static async Task<User> AddHouseholdMemberAsync(ReeveDbContext dbContext, string name)
    {
        var scenesControl = await dbContext.Permissions.SingleOrDefaultAsync(p => p.Code == PermissionCodes.ScenesControl);
        if (scenesControl is null)
        {
            scenesControl = new Permission(SeedIds.PermissionScenesControlId, PermissionCodes.ScenesControl, "Use scenes", "Allows listing and activating scenes.", true);
            dbContext.Permissions.Add(scenesControl);
            dbContext.RolePermissions.Add(new RolePermission(SeedIds.HouseholdMemberRoleId, scenesControl.Id));
        }

        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        return user;
    }

    private static Scene AddScene(ReeveDbContext dbContext, Guid createdByUserId, string name)
    {
        var scene = new Scene(Guid.NewGuid(), name, null, null, null, isEnabled: true, createdByUserId, DateTimeOffset.UtcNow);
        dbContext.Scenes.Add(scene);
        return scene;
    }

    [Fact]
    public async Task GetAccessibleScenesFilterAsync_returns_all_scenes_by_default_for_a_scene_viewer()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetAccessibleScenesFilterAsync_returns_all_scenes_by_default_for_a_scene_viewer));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var sceneA = AddScene(dbContext, user.Id, "Movie");
        var sceneB = AddScene(dbContext, user.Id, "Goodnight");
        await dbContext.SaveChangesAsync();

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);
        var filter = await service.GetAccessibleScenesFilterAsync(user.Id);
        var visible = await dbContext.Scenes.Where(filter).Select(s => s.Id).ToListAsync();

        visible.Should().Contain(new[] { sceneA.Id, sceneB.Id }, because: "with no override every visible-to-scenes user has access to every scene by default");
    }

    [Fact]
    public async Task GetAccessibleScenesFilterAsync_excludes_a_scene_revoked_by_a_hidden_override()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetAccessibleScenesFilterAsync_excludes_a_scene_revoked_by_a_hidden_override));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var openScene = AddScene(dbContext, user.Id, "Goodnight");
        var revokedScene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(user.Id, revokedScene.Id, SceneAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);
        var filter = await service.GetAccessibleScenesFilterAsync(user.Id);
        var visible = await dbContext.Scenes.Where(filter).Select(s => s.Id).ToListAsync();

        visible.Should().Contain(openScene.Id);
        visible.Should().NotContain(revokedScene.Id, because: "a Hidden override revokes the scene from the user's list");

        (await service.CanAccessSceneAsync(user.Id, revokedScene.Id)).Should().BeFalse();
        (await service.CanAccessSceneAsync(user.Id, openScene.Id)).Should().BeTrue();
    }

    [Theory]
    [InlineData(2026, 1, 13, 2, true, "Tue 02:00 UTC = Mon 21:00 New York is inside the Monday 20:00-06:00 window")]
    [InlineData(2026, 1, 12, 21, false, "Mon 21:00 UTC = Mon 16:00 New York is outside the window")]
    [InlineData(2026, 1, 13, 10, true, "Tue 10:00 UTC = Tue 05:00 New York is the after-midnight part of the Monday window")]
    [InlineData(2026, 1, 12, 10, false, "Mon 10:00 UTC = Mon 05:00 New York belongs to Sunday's night, not Monday's")]
    [InlineData(2026, 1, 13, 11, false, "Tue 11:00 UTC = Tue 06:00 New York is the window's exclusive end")]
    public async Task GetAccessibleScenesFilterAsync_evaluates_time_windows_in_home_local_time(
        int utcYear, int utcMonth, int utcDay, int utcHour, bool expectedAccessible, string because)
    {
        using var dbContext = TestDbContextFactory.Create(
            $"{nameof(GetAccessibleScenesFilterAsync_evaluates_time_windows_in_home_local_time)}_{utcDay}_{utcHour}");

        var home = await dbContext.Homes.SingleAsync(h => h.Id == SeedIds.HomeId);
        home.SetTimeZone("America/New_York");

        var user = await AddHouseholdMemberAsync(dbContext, "member");

        var restrictedScene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessTimeWindows.Add(new SceneAccessTimeWindow(
            Guid.NewGuid(), user.Id, restrictedScene.Id, DayOfWeek.Monday, new TimeOnly(20, 0), new TimeOnly(6, 0)));

        var openScene = AddScene(dbContext, user.Id, "Goodnight");
        await dbContext.SaveChangesAsync();

        var instant = new DateTimeOffset(utcYear, utcMonth, utcDay, utcHour, 0, 0, TimeSpan.Zero);
        _clock.UtcNow.Returns(instant);

        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var filter = await service.GetAccessibleScenesFilterAsync(user.Id);
        var visible = await dbContext.Scenes.Where(filter).Select(s => s.Id).ToListAsync();

        visible.Should().Contain(openScene.Id, because: "a scene with no time window is always visible to a scene-viewer");
        visible.Contains(restrictedScene.Id).Should().Be(expectedAccessible, because);

        (await service.CanAccessSceneAsync(user.Id, restrictedScene.Id)).Should().Be(expectedAccessible,
            because: "CanAccessSceneAsync and GetAccessibleScenesFilterAsync must resolve the same window identically");
    }

    [Fact]
    public async Task A_household_time_zone_this_host_cannot_resolve_denies_every_time_windowed_scene()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(A_household_time_zone_this_host_cannot_resolve_denies_every_time_windowed_scene));
        var home = await dbContext.Homes.SingleAsync(h => h.Id == SeedIds.HomeId);
        home.SetTimeZone($"Not/Zone_{Guid.NewGuid():N}");
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var restrictedScene = AddScene(dbContext, user.Id, "Movie");
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            dbContext.SceneAccessTimeWindows.Add(new SceneAccessTimeWindow(Guid.NewGuid(), user.Id, restrictedScene.Id, day, new TimeOnly(0, 0), new TimeOnly(23, 59)));
        }

        var openScene = AddScene(dbContext, user.Id, "Goodnight");
        await dbContext.SaveChangesAsync();
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var visible = await dbContext.Scenes.Where(await service.GetAccessibleScenesFilterAsync(user.Id)).Select(s => s.Id).ToListAsync();

        visible.Should().Contain(openScene.Id);
        visible.Should().NotContain(restrictedScene.Id);
        (await service.CanAccessSceneAsync(user.Id, restrictedScene.Id)).Should().BeFalse();
    }

    [Theory]
    [InlineData(DayOfWeek.Sunday, 22, 6, 12, 5, 0, true)]
    [InlineData(DayOfWeek.Sunday, 22, 6, 11, 5, 0, false)]
    [InlineData(DayOfWeek.Monday, 22, 0, 13, 0, 0, false)]
    [InlineData(DayOfWeek.Monday, 22, 0, 12, 23, 59, true)]
    public async Task The_scene_filter_and_the_point_check_agree_across_the_week_wrap_and_a_midnight_end(
        DayOfWeek windowDay, int startHour, int endHour, int utcDay, int utcHour, int utcMinute, bool expectedAccessible)
    {
        using var dbContext = TestDbContextFactory.Create(
            $"{nameof(The_scene_filter_and_the_point_check_agree_across_the_week_wrap_and_a_midnight_end)}_{windowDay}_{endHour}_{utcDay}_{utcHour}_{utcMinute}");
        var home = await dbContext.Homes.SingleAsync(h => h.Id == SeedIds.HomeId);
        home.SetTimeZone("Etc/UTC");
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var restrictedScene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessTimeWindows.Add(new SceneAccessTimeWindow(
            Guid.NewGuid(), user.Id, restrictedScene.Id, windowDay, new TimeOnly(startHour, 0), new TimeOnly(endHour, 0)));
        await dbContext.SaveChangesAsync();
        _clock.UtcNow.Returns(new DateTimeOffset(2026, 1, utcDay, utcHour, utcMinute, 0, TimeSpan.Zero));
        var service = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), _clock);

        var visible = await dbContext.Scenes.Where(await service.GetAccessibleScenesFilterAsync(user.Id)).Select(s => s.Id).ToListAsync();

        visible.Contains(restrictedScene.Id).Should().Be(expectedAccessible);
        (await service.CanAccessSceneAsync(user.Id, restrictedScene.Id)).Should().Be(expectedAccessible);
    }
}
