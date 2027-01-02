using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.IntegrationTests.Changes;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class AutomationPartialLoadTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    private readonly PartedGroupRig<AutomationRows> rig = new(ConfigGroup.Automations, AutomationStateLoader.Parts);
    private readonly Guid userId = Guid.NewGuid();
    private Guid automationId;

    public async ValueTask InitializeAsync()
    {
        var db = rig.Db;
        db.SeedUser(userId);
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wf", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflow.Id, null, true, false, userId, Now);
        automationId = automation.Id;
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automationId, "Cron", "{}", true, Now));
        await db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => rig.DisposeAsync();

    [Fact]
    public Task A_new_trigger_is_read() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automationId, "Sun", "{}", true, Now));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public Task A_hold_changes_whether_the_automation_runs() => rig.AssertPartialEqualsFullAsync(() =>
    {
        rig.Db.AutomationHolds.Add(new AutomationHold(automationId, AutomationDisabledReasons.DeviceModel, null, Now));
        return rig.Db.SaveChangesAsync();
    });

    [Fact]
    public async Task A_changed_trigger_keeps_the_automations_it_holds()
    {
        await using var pass = await SnapshotPass.BeginAsync(rig.Db);
        var held = await AutomationStateLoader.LoadAsync(pass.Db, CancellationToken.None);
        await rig.Db.AutomationTriggers.ExecuteUpdateAsync(update => update.SetProperty(row => row.IsEnabled, false));

        await using var later = await SnapshotPass.BeginAsync(rig.Db);
        var read = await AutomationStateLoader.Parts.ReadAsync(
            later.Db, held, new HashSet<Type> { typeof(AutomationTrigger) }, CancellationToken.None);

        read.Automations.Should().BeSameAs(held.Automations);
        read.Triggers.Should().ContainSingle().Which.IsEnabled.Should().BeFalse();
    }
}
