using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class MissingReferenceAlertsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);

    private static MissingReferenceAlerts Reconciler(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new MissingReferenceAlerts(db, db.WorkflowStore(), new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()),
            new EfOpenAlertReader(scopes), new TestClock(Now), NullLogger<MissingReferenceAlerts>.Instance);
    }

    private static Task<List<AlertRow>> ActiveAsync(ReeveDbContext db) =>
        db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind.EndsWith(".references_missing")).ToListAsync();

    [Fact]
    public async Task A_scene_and_a_shared_dashboard_on_a_removed_device_raise_one_alert_each_and_clear_once_repaired()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var kept = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, kept, "0xEEEE0001", "Kept Light", "Light", null, DeviceAvailability.Online, Now);
        var removed = Guid.NewGuid();
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, kept, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, removed, "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        db.Scenes.Add(scene);
        var brokenDefinition = $$$"""{"rootContainer":{"id":"r","widgets":[{"id":"w","type":"device","deviceId":"{{{removed}}}"}]}}""";
        var shared = new SharedDashboard(Guid.NewGuid(), "Hall", brokenDefinition, false, Now);
        db.SharedDashboards.Add(shared);
        db.UserDashboards.Add(new UserDashboard(Guid.NewGuid(), userId, "Mine", brokenDefinition, 0, Now));
        await db.SaveChangesAsync();

        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        var open = await ActiveAsync(db);
        open.Select(row => row.Kind).Should().BeEquivalentTo(["scene.references_missing", "dashboard.references_missing"],
            "a personal dashboard raises nothing, and a second pass adds no alert");
        open.Single(row => row.Kind == "scene.references_missing").Message.Should().Contain("'Evening'");

        await db.SceneDeviceActions.Where(action => action.LogicalDeviceId == removed).ExecuteDeleteAsync();
        await db.SharedDashboards.Where(dashboard => dashboard.Id == shared.Id).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty("a repaired scene and a deleted dashboard both clear");
    }

    [Fact]
    public async Task An_automation_whose_trigger_names_a_removed_device_raises_its_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Doorbell", null, workflow.Id, null, true, false, userId, Now, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{Guid.NewGuid()}}","eventType":"button.singleClick"}""", true, Now));
        await db.SaveChangesAsync();

        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        var alert = (await ActiveAsync(db)).Should().ContainSingle().Subject;
        alert.Kind.Should().Be("automation.references_missing");
        alert.ParametersJson.Should().Contain(automation.Id.ToString("D"));
        alert.Message.Should().Contain("'Doorbell'");
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task An_automation_held_for_a_removed_device_keeps_its_reference_alert_only_when_it_is_switched_off(bool switchedOn, int alerts)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Doorbell", null, workflow.Id, null, switchedOn, false, userId, Now, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "DeviceEvent",
            $$"""{"deviceId":"{{Guid.NewGuid()}}","eventType":"button.singleClick"}""", true, Now));
        db.AutomationHolds.Add(new AutomationHold(automation.Id, AutomationDisabledReasons.DeviceRemoved, null, Now));
        await db.SaveChangesAsync();

        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().HaveCount(alerts);
    }

    [Theory]
    [InlineData("scene")]
    [InlineData("workflow")]
    [InlineData("geofence")]
    public async Task An_automation_that_loses_a_scene_a_called_workflow_or_a_geofence_raises_its_alert(string removed)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        var geofence = new Geofence(Guid.NewGuid(), "Home", 50, 20, 100, userId);
        db.Scenes.Add(scene);
        db.Geofences.Add(geofence);
        var called = SeededWorkflow.New(Guid.NewGuid(), "Called", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(called);
        var definition = $$$"""
        {"nodes":[
          {"id":"scene","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{scene.Id}}}"}},
          {"id":"call","blockTypeId":"SubWorkflow","position":{"x":0,"y":0},"configuration":{"WorkflowId":"{{{called.Id}}}"}}],"edges":[]}
        """;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, definition,
            """[{"name":"Mood","type":"Scene"}]""", null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Arrival", null, workflow.Id, $$"""{"Mood":"{{scene.Id}}"}""", true, false, userId, Now, null);
        var trigger = new AutomationTrigger(Guid.NewGuid(), automation.Id, "GeofenceEnter", $$"""{"geofenceId":"{{geofence.Id}}"}""", true, Now);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(trigger);
        await db.SaveChangesAsync();
        await Reconciler(db).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().BeEmpty("everything the automation names exists");

        var (target, places) = removed switch
        {
            "scene" => (scene.Id, new[] { "input:Mood", "workflow:node:scene" }),
            "workflow" => (called.Id, ["workflow:node:call"]),
            _ => (geofence.Id, [$"trigger:{trigger.Id}"]),
        };
        await db.Scenes.Where(row => row.Id == target).ExecuteDeleteAsync();
        await db.Geofences.Where(row => row.Id == target).ExecuteDeleteAsync();
        await using var workflows = db.WorkflowStore();
        await workflows.Workflows.Where(row => row.Id == target).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        var alert = (await ActiveAsync(db)).Should().ContainSingle().Subject;
        alert.Kind.Should().Be("automation.references_missing");
        alert.ParametersJson.Should().Contain(automation.Id.ToString("D"));
        alert.Message.Should().Contain($": {places.Length};");
        var missing = (await MissingReferenceReader.ForAutomationsAsync(db, workflows,
            await db.Automations.AsNoTracking().Include(row => row.Triggers).ToListAsync(), CancellationToken.None))[automation.Id]
            .Select(reference => reference.ToResponse()).ToList();
        missing.Should().HaveCount(places.Length).And.OnlyContain(reference => reference.Kind == removed && reference.TargetId == target);
        missing.Should().OnlyContain(reference => places.Any(place => reference.Location.StartsWith(place, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_automation_for_any_geofence_misses_none()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Arrival", null, workflow.Id, null, true, false, userId, Now, null);
        db.Automations.Add(automation);
        foreach (var configuration in new[] { "{}", """{"geofenceId":""}""", """{"geofenceId":null}""" })
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, "GeofenceLeave", configuration, true, Now));
        await db.SaveChangesAsync();

        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty();
    }

    private static string Calls(Guid workflowId) =>
        $$$"""{"nodes":[{"id":"call","blockTypeId":"SubWorkflow","position":{"x":0,"y":0},"configuration":{"WorkflowId":"{{{workflowId}}}"}}],"edges":[]}""";

    private static string Activates(Guid sceneId) =>
        $$$"""{"nodes":[{"id":"scene","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{sceneId}}}"}}],"edges":[]}""";

    private static async Task<IReadOnlyList<MissingReference>> ReadAsync(ReeveDbContext db, Guid automationId)
    {
        var automations = await db.Automations.AsNoTracking().Include(row => row.Triggers).ToListAsync();
        return (await MissingReferenceReader.ForAutomationsAsync(db, db.WorkflowStore(), automations, CancellationToken.None))[automationId].ToList();
    }

    private static async Task<Automation> SeedAutomationAsync(ReeveDbContext db, Guid userId, Guid workflowId)
    {
        var automation = new Automation(Guid.NewGuid(), "Arrival", null, workflowId, null, true, false, userId, Now, null);
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        return automation;
    }

    private static async Task<Guid> SeedCalledAsync(ReeveDbContext db, Guid userId, string name, string definition, Guid? id = null)
    {
        var workflow = SeededWorkflow.New(id ?? Guid.NewGuid(), name, null, definition, null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    [Fact]
    public async Task A_scene_removed_from_a_workflow_called_two_levels_down_raises_the_automation_alert_and_clears_after_the_repair()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var sceneId = Guid.NewGuid();
        var deepest = await SeedCalledAsync(db, userId, "Lights out", Activates(sceneId));
        var middle = await SeedCalledAsync(db, userId, "Leaving", Calls(deepest));
        var root = await SeedCalledAsync(db, userId, "Door", Calls(middle));
        var automation = await SeedAutomationAsync(db, userId, root);

        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        var alert = (await ActiveAsync(db)).Should().ContainSingle().Subject;
        alert.Kind.Should().Be("automation.references_missing");
        alert.ParametersJson.Should().Contain(automation.Id.ToString("D"));
        alert.Message.Should().Contain("'Arrival'").And.Contain("'Lights out'").And.NotContain("'Leaving'");
        var missing = (await ReadAsync(db, automation.Id)).Should().ContainSingle().Subject.ToResponse();
        missing.Kind.Should().Be("scene");
        missing.TargetId.Should().Be(sceneId);
        missing.CalledWorkflowId.Should().Be(deepest);
        missing.CalledWorkflowName.Should().Be("Lights out");

        db.Scenes.Add(new Scene(sceneId, "Night", null, null, null, true, userId, Now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task Workflows_that_call_each_other_are_read_once_each()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var first = Guid.NewGuid();
        var second = await SeedCalledAsync(db, userId, "Second", $$$"""
        {"nodes":[
          {"id":"scene","blockTypeId":"ActivateScene","position":{"x":0,"y":0},"configuration":{"Scene":"{{{Guid.NewGuid()}}}"}},
          {"id":"call","blockTypeId":"SubWorkflow","position":{"x":0,"y":0},"configuration":{"WorkflowId":"{{{first}}}"}}],"edges":[]}
        """);
        await SeedCalledAsync(db, userId, "First", Calls(second), first);
        var automation = await SeedAutomationAsync(db, userId, first);

        var missing = await ReadAsync(db, automation.Id);

        missing.Should().ContainSingle().Which.CalledWorkflowId.Should().Be(second);
    }

    [Fact]
    public async Task A_removed_device_in_a_called_workflow_is_not_listed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var called = await SeedCalledAsync(db, userId, "Called", $$$"""
        {"nodes":[
          {"id":"__workflow_input__","blockTypeId":"WorkflowInput","position":{"x":0,"y":0}},
          {"id":"set","blockTypeId":"SetProperty","position":{"x":0,"y":0},"typeArguments":{"T":"Boolean"}}],
         "edges":[{"id":"e","sourceNodeId":"__workflow_input__","targetNodeId":"set","mappings":{
          "Target":{"type":"literal","literalValue":{"deviceId":"{{{Guid.NewGuid()}}}","key":"light.isOn"}},
          "Value":{"type":"literal","literalValue":true}} }]}
        """);
        var automation = await SeedAutomationAsync(db, userId, await SeedCalledAsync(db, userId, "Root", Calls(called)));

        var direct = await SeedAutomationAsync(db, userId, called);

        (await ReadAsync(db, automation.Id)).Should().BeEmpty();
        (await ReadAsync(db, direct.Id)).Should().ContainSingle().Which.Kind.Should().Be(MissingReferenceKind.Device);
    }

    [Fact]
    public async Task A_failed_alert_write_leaves_the_others_written_and_fails_the_pass()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        foreach (var name in new[] { "Evening", "Morning" })
        {
            var scene = new Scene(Guid.NewGuid(), name, null, null, null, true, userId, Now);
            scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, Guid.NewGuid(), "light.isOn", """{"kind":0,"boolValue":true}""", Now));
            db.Scenes.Add(scene);
        }

        await db.SaveChangesAsync();
        var registry = Substitute.For<IAlertRegistry>();
        registry.RaiseAsync(default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("down"));
        var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        var sut = new MissingReferenceAlerts(db, db.WorkflowStore(), registry,
            new EfOpenAlertReader(services.GetRequiredService<IServiceScopeFactory>()), new TestClock(Now), NullLogger<MissingReferenceAlerts>.Instance);

        var pass = () => sut.ReconcileAsync(CancellationToken.None);

        (await pass.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions.Should().HaveCount(2);
        await registry.ReceivedWithAnyArgs(2).RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task A_scene_named_like_a_placeholder_keeps_its_name_in_the_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var scene = new Scene(Guid.NewGuid(), "{n} lights", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, Guid.NewGuid(), "light.isOn", """{"kind":0,"boolValue":true}""", Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();

        await Reconciler(db).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().ContainSingle().Which.Message
            .Should().Be("Scene '{n} lights': actions on removed devices: 1; activation skips them.");
    }
}
