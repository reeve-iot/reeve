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
