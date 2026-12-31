using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Scenes;
using ReeveWorkflow.Core.Execution;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DependentsReaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private sealed record Home(Guid Owner, Guid Stranger, Guid SceneId, Guid ZoneId, Guid Activating, Guid Calling);

    private static DependentsReader Reader(ReeveDbContext db, params string[] permissions)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetPermissionCodesAsync(default, default).ReturnsForAnyArgs(permissions);
        authorization.CanAccessSceneAsync(default, default, default).ReturnsForAnyArgs(true);
        return new DependentsReader(db, db.WorkflowStore(), authorization);
    }

    private static string[] Everything => [PermissionCodes.AutomationsManage, PermissionCodes.DashboardsView];

    private static async Task<Guid> WorkflowAsync(ReeveDbContext db, Guid owner, string name, string definition)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, definition, null, null, true, owner, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private static async Task<Home> SeedAsync(ReeveDbContext db)
    {
        var owner = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        db.SeedUser(owner);
        db.SeedUser(stranger);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, owner, Now);
        var zone = new Geofence(Guid.NewGuid(), "Home", 50, 20, 100, owner);
        db.Scenes.Add(scene);
        db.Geofences.Add(zone);

        var activating = await WorkflowAsync(db, owner, "Activating",
            $$$"""{"nodes":[{"id":"scene","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{scene.Id}}}"}}],"edges":[]}""");
        var calling = await WorkflowAsync(db, owner, "Calling",
            $$$"""{"nodes":[{"id":"call","blockTypeId":"SubWorkflow","position":{"x":0,"y":0},"configuration":{"WorkflowId":"{{{activating}}}"}}],"edges":[]}""");
        await WorkflowAsync(db, owner, "Unrelated", """{"nodes":[],"edges":[]}""");

        var arrival = new Automation(Guid.NewGuid(), "Arrival", null, calling, null, true, false, owner, Now, null);
        db.Automations.Add(arrival);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), arrival.Id, "GeofenceEnter", $$"""{"geofenceId":"{{zone.Id}}"}""", true, Now));
        var foreign = await WorkflowAsync(db, stranger, "Foreign",
            $$$"""{"nodes":[{"id":"scene","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{scene.Id}}}"}}],"edges":[]}""");
        var secret = new Automation(Guid.NewGuid(), "Secret", null, foreign, null, true, false, stranger, Now, null);
        db.Automations.Add(secret);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), secret.Id, "GeofenceLeave", $$"""{"geofenceId":"{{zone.Id}}"}""", true, Now));

        var tile = $$$"""{"rootContainer":{"id":"r","widgets":[{"id":"w","type":"scene","sceneId":"{{{scene.Id}}}"}]}}""";
        db.SharedDashboards.Add(new SharedDashboard(Guid.NewGuid(), "Hall", tile, false, Now));
        db.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), owner, "Mine", tile, 0, Now));
        db.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), stranger, "Theirs", tile, 0, Now));
        await db.SaveChangesAsync();
        return new Home(owner, stranger, scene.Id, zone.Id, activating, calling);
    }

    [Fact]
    public async Task A_scene_lists_the_own_automations_workflows_and_visible_dashboards_that_use_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var home = await SeedAsync(db);

        var dependents = await Reader(db, Everything).OfSceneAsync(home.Owner, home.SceneId, CancellationToken.None);

        dependents.Select(item => (item.Kind, item.Name)).Should().BeEquivalentTo(
        [
            ("automation", "Arrival"), ("workflow", "Activating"), ("workflow", "Calling"),
            ("dashboard", "Hall"), ("dashboard", "Mine"),
        ]);
    }

    [Fact]
    public async Task A_workflow_lists_its_callers_and_the_automations_that_reach_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var home = await SeedAsync(db);

        var dependents = await Reader(db, Everything).OfWorkflowAsync(home.Owner, home.Activating, CancellationToken.None);

        dependents.Select(item => (item.Kind, item.Name)).Should().BeEquivalentTo([("automation", "Arrival"), ("workflow", "Calling")]);
    }

    [Fact]
    public async Task Only_an_automation_that_runs_the_workflow_directly_blocks_its_deletion()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var home = await SeedAsync(db);

        var bound = await Reader(db, Everything).OfWorkflowAsync(home.Owner, home.Calling, CancellationToken.None);
        var called = await Reader(db, Everything).OfWorkflowAsync(home.Owner, home.Activating, CancellationToken.None);

        bound.Should().ContainSingle().Which.BlocksDeletion.Should().BeTrue();
        called.Should().HaveCount(2).And.OnlyContain(item => !item.BlocksDeletion);
    }

    [Fact]
    public async Task A_zone_lists_only_the_automations_of_the_asking_user()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var home = await SeedAsync(db);

        var own = await Reader(db, Everything).OfGeofenceAsync(home.Owner, home.ZoneId, CancellationToken.None);
        var others = await Reader(db, Everything).OfGeofenceAsync(home.Stranger, home.ZoneId, CancellationToken.None);

        own.Select(item => item.Name).Should().Equal("Arrival");
        others.Select(item => item.Name).Should().Equal("Secret");
    }

    [Fact]
    public async Task A_user_without_the_right_to_automations_sees_dashboards_only()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var home = await SeedAsync(db);

        var dependents = await Reader(db, PermissionCodes.DashboardsView).OfSceneAsync(home.Owner, home.SceneId, CancellationToken.None);

        dependents.Should().OnlyContain(item => item.Kind == "dashboard").And.HaveCount(2);
    }

    [Fact]
    public async Task An_object_the_user_may_not_see_is_not_found()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var home = await SeedAsync(db);
        var authorization = Substitute.For<IAuthorizationService>();
        var reader = new DependentsReader(db, db.WorkflowStore(), authorization);

        var scene = () => reader.OfSceneAsync(home.Stranger, home.SceneId, CancellationToken.None);
        var workflow = () => reader.OfWorkflowAsync(home.Stranger, home.Activating, CancellationToken.None);
        var zone = () => reader.OfGeofenceAsync(home.Owner, Guid.NewGuid(), CancellationToken.None);

        await scene.Should().ThrowAsync<SceneNotFoundException>();
        await workflow.Should().ThrowAsync<WorkflowNotFoundException>();
        await zone.Should().ThrowAsync<KeyNotFoundException>();
    }
}
