using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Fires;

[Collection("InfrastructureIntegration")]
public sealed class FirePayloadHistoryTests
{
    [Fact]
    public async Task Only_the_run_that_went_without_a_payload_key_has_a_note_and_it_names_the_key_and_no_value()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var workflow = await FireSeed.WorkflowAsync(db, Guid.NewGuid());
        var whole = await FireSeed.TriggerAsync(db, workflow, BuiltInTriggerTypes.DeviceEvent, "{}");
        var cut = await FireSeed.TriggerAsync(db, workflow, BuiltInTriggerTypes.DeviceEvent, "{}");
        await using var replica = await AutomationReplica.StartAsync(db);
        var cycle = new SelfReferencing();
        cycle.Self = cycle;

        (await FireAsync(whole, new() { ["zone"] = "driveway" })).Should().Be(AutomationFireResult.Started);
        (await FireAsync(cut, new() { ["zone"] = "driveway", ["cycle"] = cycle })).Should().Be(AutomationFireResult.Started);
        await replica.StopAsync();

        var runs = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().ToListAsync();
        runs.Should().HaveCount(2).And.OnlyContain(run => run.Status == WorkflowExecutionStatus.Succeeded);
        var note = (await db.WorkflowStore().WorkflowExecutionLogEntries.AsNoTracking()
                .Where(entry => entry.Level == LogEntryLevel.Warning).ToListAsync())
            .Should().ContainSingle().Subject;
        note.ExecutionLogId.Should().Be(runs.Single(run => run.TriggerId == cut.Id).Id);
        note.Message.Should().Contain("cycle (not serialisable)").And.Contain("must serialise to JSON").And.NotContain("driveway");

        Task<AutomationFireResult> FireAsync(AutomationTrigger trigger, Dictionary<string, object?> payload) =>
            replica.Fires.FireAsync(
                new AutomationFire(
                    trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson,
                    DateTimeOffset.UtcNow, payload, null, null),
                CancellationToken.None);
    }

    private sealed class SelfReferencing
    {
        public SelfReferencing? Self { get; set; }
    }
}
