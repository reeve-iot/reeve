using Reeve.Tests.Shared;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Scenes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Scenes;
using Reeve.PluginAbstractions.Devices;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SceneServiceAccessControlTests
{
    private static readonly ISystemClock Clock = MakeClock();

    private static ISystemClock MakeClock()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(new DateTimeOffset(2026, 3, 31, 12, 0, 0, TimeSpan.Zero));
        return clock;
    }

    private static SceneService CreateService(ReeveDbContext dbContext)
    {
        var authorization = new Reeve.Infrastructure.Authentication.AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), Clock);
        return new SceneService(dbContext, StoredViews.Devices(dbContext), StoredViews.HeldObjects(dbContext), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Clock, Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(), authorizationService: authorization, findings: Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(), modelFindingQuery: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelFindingQuery>(), scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());
    }

    private static async Task<User> AddHouseholdMemberAsync(ReeveDbContext dbContext, string name)
    {
        await SceneControlGrant.GiveToHouseholdMembersAsync(dbContext);
        var user = new User(Guid.NewGuid(), name, name, $"{name}@example.com", UserStatus.Active, false);
        dbContext.Users.Add(user);
        dbContext.UserRoles.Add(new UserRole(user.Id, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
        return user;
    }

    private static Scene AddScene(ReeveDbContext dbContext, Guid createdByUserId, string name)
    {
        var scene = new Scene(Guid.NewGuid(), name, null, null, null, isEnabled: true, createdByUserId, Clock.UtcNow);
        dbContext.Scenes.Add(scene);
        return scene;
    }

    [Fact]
    public async Task GetScenesAsync_excludes_a_scene_revoked_from_the_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetScenesAsync_excludes_a_scene_revoked_from_the_user));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var openScene = AddScene(dbContext, user.Id, "Goodnight");
        var revokedScene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(user.Id, revokedScene.Id, SceneAccessOverrideMode.Hidden, Clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var result = await CreateService(dbContext).GetScenesAsync(user.Id);

        result.Select(s => s.Id).Should().Contain(openScene.Id);
        result.Select(s => s.Id).Should().NotContain(revokedScene.Id, because: "a revoked scene must not appear in the user's runnable list");
    }

    [Fact]
    public async Task ActivateSceneAsync_throws_access_denied_for_a_revoked_scene()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateSceneAsync_throws_access_denied_for_a_revoked_scene));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var scene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(user.Id, scene.Id, SceneAccessOverrideMode.Hidden, Clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = async () => await CreateService(dbContext).ActivateSceneAsync(user.Id, scene.Id);

        await act.Should().ThrowAsync<SceneAccessDeniedException>(because: "a user without scene access must be 403 on activate");
    }

    [Fact]
    public async Task GetSceneAsync_throws_not_found_for_a_revoked_scene()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(GetSceneAsync_throws_not_found_for_a_revoked_scene));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var scene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(user.Id, scene.Id, SceneAccessOverrideMode.Hidden, Clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = async () => await CreateService(dbContext).GetSceneAsync(user.Id, scene.Id);

        await act.Should().ThrowAsync<SceneNotFoundException>(because: "a revoked scene's existence is hidden from the user (404, not 403)");
    }

    [Fact]
    public async Task ActivateSceneAsync_allows_a_scene_viewer_without_any_override()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateSceneAsync_allows_a_scene_viewer_without_any_override));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var scene = AddScene(dbContext, user.Id, "Movie");
        await dbContext.SaveChangesAsync();

        var act = async () => await CreateService(dbContext).ActivateSceneAsync(user.Id, scene.Id);

        await act.Should().NotThrowAsync(because: "default-allow: a scene viewer with no revocation may activate any scene");
    }

    [Fact]
    public async Task ActivateSceneAsync_system_context_bypasses_the_acl_even_when_revoked_for_a_user()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(ActivateSceneAsync_system_context_bypasses_the_acl_even_when_revoked_for_a_user));
        var user = await AddHouseholdMemberAsync(dbContext, "member");
        var scene = AddScene(dbContext, user.Id, "Movie");
        dbContext.SceneAccessOverrides.Add(new SceneAccessOverride(user.Id, scene.Id, SceneAccessOverrideMode.Hidden, Clock.UtcNow));
        await dbContext.SaveChangesAsync();

        var act = async () => await CreateService(dbContext).ActivateSceneAsync(Guid.Empty, scene.Id);

        await act.Should().NotThrowAsync(because: "the system/automation path is not subject to any per-user scene ACL");
    }
}
