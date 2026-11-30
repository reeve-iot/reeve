using AwesomeAssertions;
using Reeve.Domain.Authorization;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;

namespace Reeve.Domain.Tests;

public sealed class SceneAccessAuthorizationTests
{
    private static readonly IReadOnlyCollection<string> SceneManager = [PermissionCodes.ScenesManage];

    private static readonly IReadOnlyCollection<string> SceneRunnerOnly = [PermissionCodes.ScenesControl];

    private static readonly IReadOnlyCollection<string> DevicesViewerOnly = [PermissionCodes.DevicesView, PermissionCodes.DevicesControl];

    private static readonly IReadOnlyCollection<string> NoPermissions = [];

    [Fact]
    public void ResolveSceneAccess_grants_access_by_default_for_a_scene_manager()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            SceneManager,
            overrideMode: null,
            isWithinAllowedWindow: true,
            isTimeRestricted: false);

        result.CanAccess.Should().BeTrue();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.RolePermissions);
        result.OverrideMode.Should().BeNull();
        result.IsTimeRestricted.Should().BeFalse();
        result.IsWithinAllowedWindow.Should().BeTrue();
    }

    [Fact]
    public void ResolveSceneAccess_grants_access_to_a_scene_runner_without_scene_manage()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            SceneRunnerOnly,
            overrideMode: null);

        result.CanAccess.Should().BeTrue();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.RolePermissions);
    }

    [Fact]
    public void ResolveSceneAccess_denies_a_device_controller_who_holds_no_scene_permission()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            DevicesViewerOnly,
            overrideMode: null);

        result.CanAccess.Should().BeFalse();
    }

    [Fact]
    public void ResolveSceneAccess_denies_when_hidden_override_present()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            SceneManager,
            overrideMode: SceneAccessOverrideMode.Hidden,
            isWithinAllowedWindow: true,
            isTimeRestricted: false);

        result.CanAccess.Should().BeFalse();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.HiddenOverride);
        result.OverrideMode.Should().Be(SceneAccessOverrideMode.Hidden);
    }

    [Fact]
    public void ResolveSceneAccess_denies_when_outside_time_window()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            SceneManager,
            overrideMode: null,
            isWithinAllowedWindow: false,
            isTimeRestricted: true);

        result.CanAccess.Should().BeFalse();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.TimeWindowRestriction);
        result.IsTimeRestricted.Should().BeTrue();
        result.IsWithinAllowedWindow.Should().BeFalse();
    }

    [Fact]
    public void ResolveSceneAccess_time_window_restriction_takes_precedence_over_hidden_override()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            SceneManager,
            overrideMode: SceneAccessOverrideMode.Hidden,
            isWithinAllowedWindow: false,
            isTimeRestricted: true);

        result.CanAccess.Should().BeFalse();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.TimeWindowRestriction);
    }

    [Fact]
    public void ResolveSceneAccess_grants_access_when_inside_time_window()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            SceneManager,
            overrideMode: null,
            isWithinAllowedWindow: true,
            isTimeRestricted: true);

        result.CanAccess.Should().BeTrue();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.RolePermissions);
        result.IsTimeRestricted.Should().BeTrue();
    }

    [Fact]
    public void ResolveSceneAccess_denies_a_user_who_cannot_see_scenes_at_all()
    {
        var result = AuthorizationPolicyEvaluator.ResolveSceneAccess(
            NoPermissions,
            overrideMode: null);

        result.CanAccess.Should().BeFalse();
        result.ResolutionSource.Should().Be(SceneAccessResolutionSource.RolePermissions);
    }

    [Fact]
    public void SceneAccessTimeWindow_built_via_ctor_feeds_the_shared_window_evaluator()
    {
        var crossing = new SceneAccessTimeWindow(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DayOfWeek.Saturday,
            new TimeOnly(19, 0), new TimeOnly(2, 0));
        var windows = new[] { (crossing.DayOfWeek, crossing.StartTime, crossing.EndTime) };

        var saturday2000 = new DateTimeOffset(2024, 1, 13, 20, 0, 0, TimeSpan.Zero);
        var saturday1200 = new DateTimeOffset(2024, 1, 13, 12, 0, 0, TimeSpan.Zero);

        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, saturday2000, "Etc/UTC")
            .Should().BeTrue("20:00 is inside the 19:00-02:00 weekend-evening window");
        AuthorizationPolicyEvaluator.IsWithinAllowedWindow(windows, saturday1200, "Etc/UTC")
            .Should().BeFalse("12:00 is outside the 19:00-02:00 weekend-evening window");
    }

    [Fact]
    public void SceneAccessTimeWindow_constructor_throws_when_start_equals_end()
    {
        var act = () => new SceneAccessTimeWindow(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DayOfWeek.Monday,
            new TimeOnly(9, 0), new TimeOnly(9, 0));

        act.Should().Throw<ArgumentException>().WithParameterName("startTime");
    }

    [Fact]
    public void SceneAccessTimeWindow_constructor_succeeds_with_valid_arguments()
    {
        var id = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var sceneId = Guid.NewGuid();

        var window = new SceneAccessTimeWindow(
            id, userId, sceneId, DayOfWeek.Sunday,
            new TimeOnly(18, 0), new TimeOnly(21, 0));

        window.Id.Should().Be(id);
        window.UserId.Should().Be(userId);
        window.SceneId.Should().Be(sceneId);
        window.DayOfWeek.Should().Be(DayOfWeek.Sunday);
        window.StartTime.Should().Be(new TimeOnly(18, 0));
        window.EndTime.Should().Be(new TimeOnly(21, 0));
    }

    [Fact]
    public void SceneAccessOverride_ctor_and_SetMode_round_trip()
    {
        var userId = Guid.NewGuid();
        var sceneId = Guid.NewGuid();
        var created = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var entity = new SceneAccessOverride(userId, sceneId, SceneAccessOverrideMode.Hidden, created);

        entity.UserId.Should().Be(userId);
        entity.SceneId.Should().Be(sceneId);
        entity.Mode.Should().Be(SceneAccessOverrideMode.Hidden);
        entity.CreatedAtUtc.Should().Be(created);
        entity.UpdatedAtUtc.Should().Be(created);

        var updated = created.AddHours(1);
        entity.SetMode(SceneAccessOverrideMode.Hidden, updated);
        entity.UpdatedAtUtc.Should().Be(updated);
    }
}
