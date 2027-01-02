using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Alerts.Following;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Expressions;
using Reeve.Application.Alerts;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class ReplaceModelScanJobsWithEventsMigrationTests
{
    private const string BeforeMigration = "20270102015002_StoreExpressionDeviceIds";

    private static readonly DateTimeOffset Created = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_open_scan_job_becomes_the_change_it_stood_for_and_the_other_jobs_stay()
    {
        await using var db = await PreviousAsync(nameof(Every_open_scan_job_becomes_the_change_it_stood_for_and_the_other_jobs_stay));
        var structural = Guid.NewGuid();
        var keyed = Guid.NewGuid();
        var whole = Guid.NewGuid();
        var emptied = Guid.NewGuid();
        var settled = Guid.NewGuid();
        var finished = Guid.NewGuid();
        var collapsing = Guid.NewGuid();
        var modelEvent = Guid.NewGuid();
        await AddJobAsync(db, "revalidate", "running", structural, modelEvent, null);
        await AddJobAsync(db, "revalidate", "queued", keyed, null, ["light.isOn", "light.level"]);
        await AddJobAsync(db, "revalidate", "queued", whole, null, null);
        await AddJobAsync(db, "revalidate", "queued", emptied, null, []);
        await AddJobAsync(db, "settle", "queued", settled, null, null);
        await AddJobAsync(db, "revalidate", "done", finished, Guid.NewGuid(), null);
        await AddJobAsync(db, "settle", "failed", finished, null, null);
        await AddJobAsync(db, "collapse", "queued", collapsing, null, null);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var changes = await ModelChangeRows.OfAsync(db);
        changes.Should().HaveCount(5);
        changes.Single(change => change.DeviceId == structural).Cause.Should().Be(new ModelChangeCause.Structural(modelEvent));
        changes.Single(change => change.DeviceId == keyed).Cause.Should().BeOfType<ModelChangeCause.Passthrough>()
            .Which.ChangedKeys.Should().Equal("light.isOn", "light.level");
        changes.Where(change => change.DeviceId == whole || change.DeviceId == emptied).Select(change => change.Cause)
            .Should().HaveCount(2).And.OnlyContain(cause => cause == new ModelChangeCause.Passthrough(null));
        changes.Single(change => change.DeviceId == settled).Cause.Should().Be(new ModelChangeCause.Settle());
        (await db.DeviceModelJobs.AsNoTracking().Select(job => job.DeviceId).ToListAsync(TestContext.Current.CancellationToken))
            .Should().Equal(collapsing);
    }

    [Fact]
    public async Task A_home_upgraded_with_things_already_wrong_is_judged_by_the_events_the_upgrade_stores()
    {
        await using var db = await PreviousAsync(nameof(A_home_upgraded_with_things_already_wrong_is_judged_by_the_events_the_upgrade_stores));
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var helper = new Helper(Guid.NewGuid(), HelperType.ExpressionDerived, "warm", "warm", "null", "{}", null, userId, Created,
            resultType: "Boolean?");
        helper.SetExpression("${device.Kitchen.light.isOn}", 100, Created);
        db.Helpers.Add(helper);
        foreach (var key in ExpressionDependencyWalker.Instance.DependenciesFromSource("${device.Kitchen.light.isOn}"))
            db.HelperExpressionDependencies.Add(new HelperExpressionDependency(Guid.NewGuid(), helper.Id, key, Created));
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Created, null);
        await db.SeedWorkflowAsync(workflow);
        var freed = new Automation(Guid.NewGuid(), "Repaired", null, workflow.Id, null, true, false, userId, Created, null);
        var arrival = new Automation(Guid.NewGuid(), "Arrival", null, workflow.Id, null, true, false, userId, Created, null);
        db.Automations.AddRange(freed, arrival);
        db.AutomationHolds.Add(new AutomationHold(freed.Id, AutomationDisabledReasons.DeviceRemoved, null, Created));
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), arrival.Id, "GeofenceEnter",
            $$"""{"geofenceId":"{{Guid.NewGuid()}}"}""", true, Created));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
        await DeliverAsync(db);

        (await db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == HelperReferenceAlerts.Kind)
                .Select(row => row.Message).SingleAsync(TestContext.Current.CancellationToken))
            .Should().Contain("'warm'").And.Contain("names the device 'Kitchen'");
        (await db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == MissingReferenceAlerts.AutomationKind)
                .Select(row => row.Message).SingleAsync(TestContext.Current.CancellationToken))
            .Should().Contain("'Arrival'");
        (await db.AutomationHolds.AsNoTracking().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_alerts_of_held_automations_are_right_in_either_order_of_the_upgrade_events(bool causesFirst)
    {
        await using var db = await PreviousAsync($"{nameof(The_alerts_of_held_automations_are_right_in_either_order_of_the_upgrade_events)}-{causesFirst}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "WF", null, "{}", null, null, true, userId, Created, null);
        await db.SeedWorkflowAsync(workflow);
        var off = new Automation(Guid.NewGuid(), "Off", null, workflow.Id, null, false, false, userId, Created, null);
        var on = new Automation(Guid.NewGuid(), "On", null, workflow.Id, null, true, false, userId, Created, null);
        var unheld = new Automation(Guid.NewGuid(), "Unheld", null, workflow.Id, null, true, false, userId, Created, null);
        db.Automations.AddRange(off, on, unheld);
        foreach (var held in new[] { off, on })
        {
            db.AutomationHolds.Add(new AutomationHold(held.Id, AutomationDisabledReasons.DeviceModel, "Missing.", Created));
            db.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), await SeedDeviceAsync(db), "automation", held.Id, "trigger:one",
                "device.capability.missing", "Missing.", FindingSeverity.Error, null, Created));
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var kind = AlertKindCatalog.All["automation.disabled"];
        await using (var raise = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await new EfAlertRegistry(db).SettleWithinAsync(
                [.. new[] { off, on, unheld }.Select(automation => new AlertRaiseRequest(
                    AlertFingerprint.Create(kind, new Dictionary<string, string?> { ["automationId"] = automation.Id.ToString("D") }),
                    IssueSeverity.Error,
                    new AlertPayload($"'{automation.Name}' was disabled.", null, null, kind.DocumentationPath, null), Created))],
                [], Created, TestContext.Current.CancellationToken);
            await raise.CommitAsync(TestContext.Current.CancellationToken);
        }

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
        var rows = await db.Set<BusinessEventRow>().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        var causes = BusinessEventRegistry.Read<AutomationHoldCausesChanged>(
            rows.Single(row => row.Type == "automations.hold-causes-changed").Payload);
        var changed = BusinessEventRegistry.Read<AutomationHoldsChanged>(
            rows.Single(row => row.Type == "automations.holds-changed").Payload);
        changed.AutomationIds.Should().BeEquivalentTo([off.Id, on.Id, unheld.Id]);
        changed.Resumed.Should().BeEmpty();

        var clock = new TestClock(Created);
        async Task CausesAsync()
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await new HeldAutomationCauses(new IgnoredEvents(), clock)
                .HandleAsync(causes, new DeliveredIn(db), TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        async Task AlertsAsync()
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await new DisabledAutomationAlerts(db, new EfAlertRegistry(db), clock)
                .SettleAsync(changed.AutomationIds, changed.Resumed, TestContext.Current.CancellationToken);
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }

        Func<Task>[] deliveries = [CausesAsync, AlertsAsync];
        foreach (var deliver in (causesFirst ? deliveries : deliveries.Reverse()).Concat(deliveries))
        {
            await deliver();
            db.ChangeTracker.Clear();
        }

        var open = await db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == kind.Code)
            .Select(row => row.Message).ToListAsync(TestContext.Current.CancellationToken);
        open.Should().ContainSingle().Which.Should().Contain("'On'").And.NotContain("was disabled");
    }

    private static async Task<Guid> SeedDeviceAsync(ReeveDbContext db)
    {
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var source = new DeviceSource(instanceId, Guid.NewGuid().ToString("N"), "Light", null, Created);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null, source, Created);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return device.Id;
    }

    [Fact]
    public async Task An_upgraded_home_with_nothing_to_judge_stores_no_event()
    {
        await using var db = await PreviousAsync(nameof(An_upgraded_home_with_nothing_to_judge_stores_no_event));

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        (await db.Set<BusinessEventRow>().CountAsync(TestContext.Current.CancellationToken)).Should().Be(0);
    }

    private static async Task DeliverAsync(ReeveDbContext db)
    {
        var services = new ServiceCollection();
        services.AddHomeAlertFollowers();
        services.AddBusinessEvent<Reeve.Infrastructure.Administration.UserRemoved>("users.removed");
        services.AddAutomationFollowers();
        await using var registrations = services.BuildServiceProvider();
        var names = registrations.GetServices<BusinessEventType>().ToDictionary(type => type.Payload, type => type.Name);
        var rows = await db.Set<BusinessEventRow>().AsNoTracking().ToListAsync(TestContext.Current.CancellationToken);
        rows.Should().HaveCount(4);
        var clock = new TestClock(Created);
        var events = new IgnoredEvents();
        var context = new DeliveredIn(db);
        var workflowDb = db.WorkflowStore();
        await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);

        var causes = rows.Single(row => row.Type == names[typeof(AutomationHoldCausesChanged)]);
        await new HeldAutomationCauses(events, clock).HandleAsync(
            BusinessEventRegistry.Read<AutomationHoldCausesChanged>(causes.Payload), context, TestContext.Current.CancellationToken);
        var references = rows.Where(row => row.Type == names[typeof(MissingReferencesChanged)])
            .Select(row => BusinessEventRegistry.Read<MissingReferencesChanged>(row.Payload)).ToList();
        var registry = new EfAlertRegistry(db);
        await new HelperReferenceAlerts(db, registry, clock).SettleAsync(
            references.Single(happened => happened.Kind == HomeObjectKind.Helper).Ids, TestContext.Current.CancellationToken);
        await new MissingReferenceAlerts(db, workflowDb, registry, clock)
            .SettleAsync(HomeObjectKind.Automation,
                references.Single(happened => happened.Kind == HomeObjectKind.Automation).Ids, TestContext.Current.CancellationToken);

        var holds = rows.Single(row => row.Type == "automations.holds-changed");
        var heldBefore = BusinessEventRegistry.Read<AutomationHoldsChanged>(holds.Payload);
        var disabled = new DisabledAutomationAlerts(db, registry, clock);
        await disabled.SettleAsync(heldBefore.AutomationIds, heldBefore.Resumed, TestContext.Current.CancellationToken);

        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();
    }

    private sealed class IgnoredEvents : IBusinessEvents
    {
        public void Raise<TEvent>(ReeveDbContext db, TEvent happened)
            where TEvent : class
        {
        }
    }

    private sealed class DeliveredIn(ReeveDbContext db) : IEventContext
    {
        public ReeveDbContext Database => db;

        public void AfterCommit(Func<CancellationToken, Task> action)
        {
        }
    }

    private static Task AddJobAsync(ReeveDbContext db, string kind, string state, Guid device, Guid? modelEvent, string[]? changedKeys) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.device_model_jobs (id, kind, device_id, options, model_event_id, changed_keys, state, attempts, created_at, updated_at)
            VALUES ({Guid.NewGuid()}, {kind}, {device}, {"{}"}::jsonb, {modelEvent}, {changedKeys}, {state}, 0, {Created}, {Created})
            """, TestContext.Current.CancellationToken);

    private async Task<ReeveDbContext> PreviousAsync(string database)
    {
        var db = await TestDbContextFactory.CreateAsync(database, ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>()
            .MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        return db;
    }
}
