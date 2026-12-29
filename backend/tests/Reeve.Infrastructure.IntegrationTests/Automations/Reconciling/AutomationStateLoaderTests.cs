using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class AutomationStateLoaderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Loads_every_automation_with_its_triggers()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Loads_every_automation_with_its_triggers)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflowId = await SeedWorkflowAsync(db, userId);
        var enabled = await SeedAutomationAsync(db, workflowId, userId, isEnabled: true, "{\"in\":1}", ("Cron", "{}", true), ("Sun", "{}", false));
        var matched = await db.Automations.SingleAsync(row => row.Id == enabled);
        matched.Update(matched.Name, null, matched.WorkflowId, matched.InputParametersJson, Now, triggerMatchMode: AutomationTriggerMatchMode.All);
        await db.SaveChangesAsync();
        var disabled = await SeedAutomationAsync(db, workflowId, userId, isEnabled: false, null, ("Cron", "{}", true));

        await using var pass = await SnapshotPass.BeginAsync(db);
        var read = pass.Db;
        var (automations, triggers) = await AutomationStateLoader.LoadAsync(read, CancellationToken.None);
        var state = AutomationState.Build(automations, triggers);

        state.Automations.Keys.Should().BeEquivalentTo([enabled, disabled]);
        state.Automations[enabled].Triggers.Should().HaveCount(2);
        state.Automations[enabled].Row.Should().Match<AutomationRow>(
            row => row.IsEnabled && row.WorkflowId == workflowId && row.InputParametersJson == "{\"in\":1}" && row.CreatedByUserId == userId
                && row.MatchMode == AutomationTriggerMatchMode.All);
        state.Automations[disabled].Row.MatchMode.Should().Be(AutomationTriggerMatchMode.Any);
        state.TriggerOwners.Should().HaveCount(3).And.OnlyContain(pair => pair.Value == userId);
        state.EnabledTriggers.Should().ContainSingle("only an enabled trigger of an enabled automation is armed")
            .Which.AutomationId.Should().Be(enabled);
    }

    [Fact]
    public async Task Does_not_see_a_trigger_committed_after_the_snapshot()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(Does_not_see_a_trigger_committed_after_the_snapshot)}-{Guid.NewGuid():N}");
        var userId = Guid.NewGuid();
        db.SeedUser(userId);
        var workflowId = await SeedWorkflowAsync(db, userId);
        var automationId = await SeedAutomationAsync(db, workflowId, userId, isEnabled: true, null, ("Cron", "{}", true));
        await using var pass = await SnapshotPass.BeginAsync(db);
        var read = pass.Db;
        var first = await AutomationStateLoader.LoadAsync(read, CancellationToken.None);
        first.Triggers.Should().ContainSingle();

        var later = Guid.NewGuid();
        db.AutomationTriggers.Add(new AutomationTrigger(later, automationId, "Sun", "{}", true, Now));
        await db.SaveChangesAsync();
        var second = await AutomationStateLoader.LoadAsync(read, CancellationToken.None);

        second.Triggers.Select(trigger => trigger.Id).Should().NotContain(later).And.HaveCount(1);
    }

    private static async Task<Guid> SeedWorkflowAsync(ReeveDbContext db, Guid userId)
    {
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "Wf", null, "{}", null, null, true, userId, Now, null);
        await db.SeedWorkflowAsync(workflow);
        return workflow.Id;
    }

    private static async Task<Guid> SeedAutomationAsync(
        ReeveDbContext db, Guid workflowId, Guid userId, bool isEnabled, string? inputs,
        params (string Type, string Configuration, bool IsEnabled)[] triggers)
    {
        var automation = new Automation(Guid.NewGuid(), "Auto", null, workflowId, inputs, isEnabled, false, userId, Now);
        db.Automations.Add(automation);
        foreach (var (type, configuration, triggerEnabled) in triggers)
            db.AutomationTriggers.Add(new AutomationTrigger(Guid.NewGuid(), automation.Id, type, configuration, triggerEnabled, Now));
        await db.SaveChangesAsync();
        return automation.Id;
    }
}
