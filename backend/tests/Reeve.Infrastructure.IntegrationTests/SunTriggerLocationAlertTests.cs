using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class SunTriggerLocationAlertTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 18, 12, 0, 0, TimeSpan.Zero);
    private static readonly HomeConfig Unlocated = new("Home", null, null, 100, "Etc/UTC", null, null);
    private static readonly HomeConfig Located = Unlocated with { Latitude = 52.2297, Longitude = 21.0122 };

    private static SunTriggerLocationAlert Reconciler(ReeveDbContext db, HomeConfig home) => Reconciler(db, HomeConfigs.Of(home));

    private static SunTriggerLocationAlert Reconciler(ReeveDbContext db, IFeatureConfig<HomeConfig> home)
    {
        var services = new ServiceCollection();
        services.AddSingleton(db);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        return new SunTriggerLocationAlert(db, home, new EfAlertRegistry(db, Substitute.For<IAlertChangeNotifier>()),
            new EfOpenAlertReader(scopes), new TestClock(Now), NullLogger<SunTriggerLocationAlert>.Instance);
    }

    private static Task<List<AlertRow>> ActiveAsync(ReeveDbContext db) =>
        db.AlertRows.AsNoTracking().Where(row => row.Active && row.Kind == SunTriggerLocationAlert.Kind).ToListAsync();

    private static async Task<Guid> AddAutomationAsync(ReeveDbContext db, Guid userId, string name, bool automationEnabled, bool triggerEnabled, string triggerType = BuiltInTriggerTypes.Sun)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), name, null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), name, null, workflow.Id, null, automationEnabled, false, userId, Now, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, triggerType, """{"event":"Sunset"}""", triggerEnabled, Now));
        await db.SaveChangesAsync();
        return automation.Id;
    }

    [Fact]
    public async Task Enabled_sun_triggers_raise_one_alert_while_the_home_has_no_location_and_it_clears_once_it_has_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await AddAutomationAsync(db, userId, "Porch light", automationEnabled: true, triggerEnabled: true);
        await AddAutomationAsync(db, userId, "Blinds", automationEnabled: true, triggerEnabled: true, triggerType: "sun");
        await AddAutomationAsync(db, userId, "Paused", automationEnabled: false, triggerEnabled: true);
        await AddAutomationAsync(db, userId, "Trigger off", automationEnabled: true, triggerEnabled: false);
        await AddAutomationAsync(db, userId, "Timer", automationEnabled: true, triggerEnabled: true, triggerType: "Cron");
        var held = await AddAutomationAsync(db, userId, "Held", automationEnabled: true, triggerEnabled: true);
        db.AutomationHolds.Add(new AutomationHold(held, AutomationDisabledReasons.DeviceModel, null, Now));
        await db.SaveChangesAsync();

        await Reconciler(db, Unlocated).ReconcileAsync(CancellationToken.None);
        await Reconciler(db, Unlocated).ReconcileAsync(CancellationToken.None);

        var open = (await ActiveAsync(db)).Should().ContainSingle("a second pass adds no alert").Subject;
        open.Message.Should().Contain(": 2;", "only enabled sun triggers of automations that run wait for the location");

        await Reconciler(db, Located).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_home_without_a_location_and_without_sun_triggers_raises_nothing()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await AddAutomationAsync(db, userId, "Timer", automationEnabled: true, triggerEnabled: true, triggerType: "Cron");

        await Reconciler(db, Unlocated).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_changed_count_updates_the_open_alert()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await AddAutomationAsync(db, userId, "Porch light", automationEnabled: true, triggerEnabled: true);
        await Reconciler(db, Unlocated).ReconcileAsync(CancellationToken.None);

        await AddAutomationAsync(db, userId, "Blinds", automationEnabled: true, triggerEnabled: true);
        await Reconciler(db, Unlocated).ReconcileAsync(CancellationToken.None);

        (await ActiveAsync(db)).Should().ContainSingle().Which.Message.Should().Contain(": 2;");
    }

    [Fact]
    public async Task A_replica_without_home_settings_leaves_the_alert_as_it_is()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        await AddAutomationAsync(db, userId, "Porch light", automationEnabled: true, triggerEnabled: true);

        await Reconciler(db, HomeConfigs.NotServing()).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().BeEmpty("it cannot tell whether the home has a location");

        await Reconciler(db, Unlocated).ReconcileAsync(CancellationToken.None);
        await Reconciler(db, HomeConfigs.NotServing()).ReconcileAsync(CancellationToken.None);
        (await ActiveAsync(db)).Should().ContainSingle("nor whether the location was set since");
    }
}
