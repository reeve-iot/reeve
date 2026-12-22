using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.Automations.Fires;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

[Collection("InfrastructureIntegration")]
public sealed class FeedTriggerMultiReplicaTests : IAsyncLifetime
{
    private const string Motion = "motion.detected";

    private static readonly Guid Watched = Guid.NewGuid();
    private static readonly string MotionTrigger =
        $$"""{"deviceId":"{{Watched}}","canonicalCapabilityKey":"{{Motion}}","toValue":"true"}""";

    private readonly Guid owner = Guid.NewGuid();
    private readonly List<AutomationReplica> replicas = [];
    private ReeveDbContext db = null!;
    private Workflow workflow = null!;

    public async ValueTask InitializeAsync()
    {
        db = await TestDbContextFactory.CreateAsync();
        workflow = await FireSeed.WorkflowAsync(db, owner);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            await replica.DisposeAsync();
        }

        await db.DisposeAsync();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_report_handled_by_one_of_three_replicas_starts_one_run(int handler)
    {
        var trigger = await StartThreeAsync(BuiltInTriggerTypes.StateChange, MotionTrigger);

        await ReportMotionAsync(replicas[handler], previous: "false", current: "true");

        (await RunsAsync()).Should().ContainSingle().Which.TriggerId.Should().Be(trigger.Id);
    }

    [Fact]
    public async Task Edges_of_one_device_that_different_replicas_handle_each_start_a_run()
    {
        await StartThreeAsync(BuiltInTriggerTypes.StateChange, MotionTrigger);

        await ReportMotionAsync(replicas[0], previous: "false", current: "true");
        await ReportMotionAsync(replicas[1], previous: "true", current: "false");
        await ReportMotionAsync(replicas[2], previous: "false", current: "true");
        await ReportMotionAsync(replicas[1], previous: "true", current: "true");

        (await RunsAsync()).Should().HaveCount(2, "each replica compares a report with the row that report replaced");
    }

    [Fact]
    public async Task Two_presses_that_look_the_same_both_start_a_run()
    {
        await StartThreeAsync(BuiltInTriggerTypes.DeviceEvent, $$"""{"deviceId":"{{Watched}}","buttonIndex":2}""");
        var press = new DeviceEventSnapshot(
            Watched, "button.singleClick", new DeviceEventPayload(ButtonIndex: 2), DateTimeOffset.UtcNow, RawPayload: """{"action":"3_single"}""");

        await replicas[0].Events.PublishAsync(press, CancellationToken.None);
        await replicas[0].Events.PublishAsync(press, CancellationToken.None);
        await replicas[1].Events.PublishAsync(press, CancellationToken.None);

        (await RunsAsync()).Should().HaveCount(3);
    }

    [Fact]
    public async Task Equal_helper_changes_made_on_two_replicas_both_start_a_run()
    {
        await StartThreeAsync(BuiltInTriggerTypes.StateChange, $$"""{"helperId":"{{Watched}}","toValue":"on"}""");

        foreach (var replica in replicas.Take(2))
        {
            await HelperEventState.EmitChangeAsync(
                replica.States, Watched, "hall", null, "off", "on", DateTimeOffset.UtcNow, CancellationToken.None);
        }

        (await RunsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task An_automation_pointed_at_another_workflow_runs_that_one_on_a_replica_that_has_not_reloaded_it()
    {
        var trigger = await StartThreeAsync(BuiltInTriggerTypes.StateChange, MotionTrigger);
        var other = await FireSeed.WorkflowAsync(db, owner);
        await db.Automations.Where(automation => automation.Id == trigger.AutomationId)
            .ExecuteUpdateAsync(update => update.SetProperty(automation => automation.WorkflowId, other.Id));

        await ReportMotionAsync(replicas[1], previous: "false", current: "true");

        (await RunsAsync()).Should().ContainSingle().Which.WorkflowId.Should().Be(other.Id);
    }

    [Fact]
    public async Task An_automation_disabled_on_a_replica_that_has_not_reloaded_it_starts_no_run()
    {
        var trigger = await StartThreeAsync(BuiltInTriggerTypes.StateChange, MotionTrigger);
        await db.Automations.Where(automation => automation.Id == trigger.AutomationId)
            .ExecuteUpdateAsync(update => update.SetProperty(automation => automation.IsEnabled, false));

        await ReportMotionAsync(replicas[1], previous: "false", current: "true");

        (await RunsAsync()).Should().BeEmpty();
    }

    private async Task<AutomationTrigger> StartThreeAsync(string triggerTypeId, string configurationJson)
    {
        var trigger = await FireSeed.TriggerAsync(db, workflow, triggerTypeId, configurationJson);
        for (var replica = 0; replica < 3; replica++)
        {
            replicas.Add(await AutomationReplica.StartAsync(db));
        }

        return trigger;
    }

    private static Task ReportMotionAsync(AutomationReplica replica, string previous, string current) =>
        replica.States.PublishAsync(
            new DeviceStateSnapshot(Watched, "hall-motion", "{}", DateTimeOffset.UtcNow)
            {
                CanonicalState = new Dictionary<string, string?> { [Motion] = current },
            },
            new DeviceStateWrite(Guid.NewGuid(), 2, key => key == Motion ? (true, previous) : (false, null)),
            CancellationToken.None);

    private async Task<List<WorkflowExecutionLog>> RunsAsync()
    {
        foreach (var replica in replicas)
        {
            await replica.StopAsync();
        }

        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().ToListAsync();
    }
}
