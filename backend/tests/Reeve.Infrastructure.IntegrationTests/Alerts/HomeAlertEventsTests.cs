using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NSubstitute;

using Reeve.Contracts;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Configuration;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;

using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Dashboard;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Geofences;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Scenes;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class HomeAlertEventsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    private const string On = """{"kind":0,"boolValue":true}""";

    private static async Task<(ReeveDbContext Db, Guid UserId)> ArrangeAsync(string test)
    {
        var db = await TestDbContextFactory.CreateAsync($"{test}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);
        return (db, userId);
    }

    private static ReeveDbContext Watched(string database) =>
        new(TestContextOptions.Watched(TestDbContextFactory.ConnectionStringForTestDatabase(database),
            Substitute.For<Reeve.Infrastructure.Changes.IChangeChannel>()).Options);

    private static SceneService Scenes(ReeveDbContext db, IBusinessEvents events) =>
        new(db, StoredViews.Devices(db), StoredViews.HeldObjects(db), events, new TestClock(Now), Substitute.For<IDeviceService>(), Substitute.For<IAuditWriter>(),
            findings: new ObjectFindings(db, events), modelFindingQuery: Substitute.For<IDeviceModelFindingQuery>(),
            scopeFactory: Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>());

    private static MissingReferenceAlerts References(ReeveDbContext db) =>
        new(db, db.WorkflowStore(), new EfAlertRegistry(db), new TestClock(Now.AddHours(1)));

    private static Task<List<AlertRow>> ActiveAsync(ReeveDbContext db, string kind) =>
        db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == kind).ToListAsync();

    private static async Task SettleAsync(ReeveDbContext db, HomeObjectKind kind, IReadOnlyList<Guid> ids)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await References(db).SettleAsync(kind, ids, CancellationToken.None);
        await transaction.CommitAsync();
    }

    private static async Task RemovedAsync(ReeveDbContext db, ObjectRemoved happened)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await ((IFollow<ObjectRemoved>)References(db)).HandleAsync(happened, Substitute.For<IEventContext>(), CancellationToken.None);
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task A_scene_save_tells_of_its_misses_only_when_they_differ_from_the_open_alert()
    {
        var database = $"scene-misses-{Guid.NewGuid():N}";
        await using var seeded = await TestDbContextFactory.CreateAsync(database);
        var userId = Guid.NewGuid();
        await seeded.SeedUserAsync(userId);
        await using var db = Watched(database);
        var device = await ModelFindingSaveScanTests.SeedDeviceAsync(db, "light.isOn");
        var events = new RecordedEvents();
        var created = await Scenes(db, events).CreateSceneAsync(userId,
            new CreateSceneRequest("Evening", null, null, null, true, [new CreateSceneDeviceActionRequest(device, "light.isOn", On)]));

        events.Of<MissingReferencesChanged>().Should().BeEmpty("a scene with every device in place concerns no alert");

        var scene = await db.Scenes.Include(item => item.DeviceActions).SingleAsync(item => item.Id == created.Id);
        var gone = Guid.NewGuid();
        db.SceneDeviceActions.Add(new SceneDeviceAction(Guid.NewGuid(), scene.Id, gone, "light.isOn", On, Now));
        await db.SaveChangesAsync();
        await RemovedAsync(db, new ObjectRemoved(HomeObjectKind.Device, [gone]));
        await RemovedAsync(db, new ObjectRemoved(HomeObjectKind.Device, [gone]));

        var raised = (await ActiveAsync(db, MissingReferenceAlerts.SceneKind)).Should().ContainSingle().Subject;
        raised.Message.Should().Contain("'Evening'");

        events.Clear();
        await Scenes(db, events).UpdateSceneAsync(userId, created.Id,
            new UpdateSceneRequest("Night", null, null, null, true, [new CreateSceneDeviceActionRequest(device, "light.isOn", On)], false));

        (await events.SentAsync<ObjectRenamed>()).Id.Should().Be(created.Id);
        var changed = events.Of<MissingReferencesChanged>().Should().ContainSingle().Subject;
        await SettleAsync(db, changed.Kind, changed.Ids);
        (await ActiveAsync(db, MissingReferenceAlerts.SceneKind)).Should().BeEmpty();

        events.Clear();
        await Scenes(db, events).DeleteSceneAsync(userId, created.Id);
        events.Of<ObjectRemoved>().Should().ContainSingle().Which.Kind.Should().Be(HomeObjectKind.Scene);
    }

    [Fact]
    public async Task A_shared_dashboard_raises_on_its_save_and_its_delete_clears_the_alert()
    {
        var (db, _) = await ArrangeAsync(nameof(A_shared_dashboard_raises_on_its_save_and_its_delete_clears_the_alert));
        await using var disposal = db;
        var events = new RecordedEvents();
        var service = new DashboardService(db, events, new TestClock(Now));
        var gone = Guid.NewGuid();
        var definition = $$$"""{"rootContainer":{"id":"r","widgets":[{"id":"w","type":"device","deviceId":"{{{gone}}}"}]}}""";

        var created = await service.CreateSharedDashboardAsync(new CreateSharedDashboardRequest("Hall", definition));

        var changed = events.Of<MissingReferencesChanged>().Should().ContainSingle().Subject;
        await SettleAsync(db, changed.Kind, changed.Ids);
        (await ActiveAsync(db, MissingReferenceAlerts.DashboardKind)).Should().ContainSingle();

        events.Clear();
        await service.DeleteSharedDashboardAsync(created.Id);
        var removed = events.Of<ObjectRemoved>().Should().ContainSingle().Subject;
        await RemovedAsync(db, removed);

        (await ActiveAsync(db, MissingReferenceAlerts.DashboardKind)).Should().BeEmpty();
    }

    [Fact]
    public async Task Removing_a_geofence_or_a_user_owned_geofence_tells_what_was_removed()
    {
        var (db, userId) = await ArrangeAsync(nameof(Removing_a_geofence_or_a_user_owned_geofence_tells_what_was_removed));
        await using var _ = db;
        var geofence = new Geofence(Guid.NewGuid(), "Work", 52, 21, 100, userId);
        db.Geofences.Add(geofence);
        await db.SaveChangesAsync();
        var events = new RecordedEvents();

        await new GeofenceService(db, events).DeleteGeofenceAsync(geofence.Id);

        var removed = events.Of<ObjectRemoved>().Should().ContainSingle().Subject;
        removed.Kind.Should().Be(HomeObjectKind.Geofence);
        removed.Ids.Should().Equal(geofence.Id);
    }

    [Fact]
    public async Task The_home_location_is_announced_only_when_it_appears_or_goes()
    {
        var (db, userId) = await ArrangeAsync(nameof(The_home_location_is_announced_only_when_it_appears_or_goes));
        await using var _ = db;
        var events = new RecordedEvents();
        var service = new HouseholdService(db, events, Substitute.For<IAuthorizationService>(), new TestClock(Now),
            Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(db), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(db));

        await service.UpdateHomeLocationAsync(userId, new UpdateHomeLocationRequest(52, 21, 100));
        await service.UpdateHomeLocationAsync(userId, new UpdateHomeLocationRequest(50, 19, 100));

        events.Of<HomeLocationChanged>().Should().ContainSingle();
    }

    [Fact]
    public async Task Only_a_newly_installed_plugin_type_is_announced()
    {
        var (db, userId) = await ArrangeAsync(nameof(Only_a_newly_installed_plugin_type_is_announced));
        await using var _ = db;
        var events = new RecordedEvents();
        var repository = Guid.NewGuid();

        await PluginInstallationWriter.UpsertAsync(db, events, repository, "acme.lamp", "1.0.0", userId, Now, CancellationToken.None);
        await db.SaveChangesAsync();
        await PluginInstallationWriter.UpsertAsync(db, events, repository, "acme.lamp", "1.1.0", userId, Now, CancellationToken.None);

        events.Of<PluginTypeChanged>().Should().ContainSingle().Which.TypeId.Should().Be("acme.lamp");
    }

    [Fact]
    public async Task A_sun_trigger_is_announced_only_while_the_home_has_no_location_and_the_event_settles_the_count()
    {
        var (db, userId) = await ArrangeAsync(nameof(A_sun_trigger_is_announced_only_while_the_home_has_no_location_and_the_event_settles_the_count));
        await using var _ = db;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Porch", null, workflow.Id, null, true, false, userId, Now, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, BuiltInTriggerTypes.Sun, """{"event":"Sunset"}""", true, Now));
        await db.SaveChangesAsync();
        var events = new RecordedEvents();
        var located = HomeConfigs.Managed(new HomeConfig("Home", 52, 21, 100, "Etc/UTC", null, null));
        var unlocated = HomeConfigs.Managed(new HomeConfig("Home", null, null, 100, "Etc/UTC", null, null));

        await SunTriggerLocationAlert.NoteAsync(db, located, events, [automation.Id], true, CancellationToken.None);
        await SunTriggerLocationAlert.NoteAsync(db, unlocated, events, [automation.Id], false, CancellationToken.None);
        events.All.Should().BeEmpty();

        await SunTriggerLocationAlert.NoteAsync(db, unlocated, events, [automation.Id], true, CancellationToken.None);
        var alert = new SunTriggerLocationAlert(db, unlocated, new EfAlertRegistry(db), new TestClock(Now));
        var happened = events.Of<SunTriggersChanged>().Should().ContainSingle().Subject;
        await ((IFollow<SunTriggersChanged>)alert).HandleAsync(happened, Substitute.For<IEventContext>(), CancellationToken.None);
        await ((IFollow<SunTriggersChanged>)alert).HandleAsync(happened, Substitute.For<IEventContext>(), CancellationToken.None);

        (await ActiveAsync(db, SunTriggerLocationAlert.Kind)).Should().ContainSingle().Which.Message.Should().Contain(": 1;");
    }

    [Fact]
    public async Task A_new_name_is_followed_by_the_open_alert_and_another_plugin_type_changes_nothing()
    {
        var (db, userId) = await ArrangeAsync(nameof(A_new_name_is_followed_by_the_open_alert_and_another_plugin_type_changes_nothing));
        await using var _ = db;
        var scene = new Scene(Guid.NewGuid(), "Evening", null, null, null, true, userId, Now);
        scene.AddDeviceAction(new SceneDeviceAction(Guid.NewGuid(), scene.Id, Guid.NewGuid(), "light.isOn", On, Now));
        db.Scenes.Add(scene);
        await db.SaveChangesAsync();
        await SettleAsync(db, HomeObjectKind.Scene, [scene.Id]);
        await db.Scenes.Where(item => item.Id == scene.Id).ExecuteUpdateAsync(set => set.SetProperty(item => item.Name, "Night"));
        db.ChangeTracker.Clear();
        var renamed = new RenamedObjectAlerts(db, db.WorkflowStore(), References(db), null!, null!, null!);

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await renamed.HandleAsync(new ObjectRenamed(HomeObjectKind.Scene, scene.Id), Substitute.For<IEventContext>(), CancellationToken.None);
            await transaction.CommitAsync();
        }

        (await ActiveAsync(db, MissingReferenceAlerts.SceneKind)).Should().ContainSingle().Which.Message.Should().Contain("'Night'");
        var scripts = new ScriptPluginAlert(db, db.WorkflowStore(), Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            new EfAlertRegistry(db), new TestClock(Now));
        await ((IFollow<PluginTypeChanged>)scripts).HandleAsync(new PluginTypeChanged("acme.lamp"), Substitute.For<IEventContext>(), CancellationToken.None);
        (await ActiveAsync(db, ScriptPluginAlert.Kind)).Should().BeEmpty();
    }
}
