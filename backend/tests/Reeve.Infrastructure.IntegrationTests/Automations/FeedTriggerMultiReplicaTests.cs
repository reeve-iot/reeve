using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.IntegrationTests.Automations.Fires;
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

    private readonly List<AutomationReplica> replicas = [];
    private MachineFireRig machine = null!;

    public async ValueTask InitializeAsync() => machine = await MachineFireRig.StartAsync();

    public async ValueTask DisposeAsync()
    {
        foreach (var replica in replicas)
        {
            await replica.DisposeAsync();
        }

        await machine.DisposeAsync();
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
                replica.States, Watched, "hall", null, "off", "on", DateTimeOffset.UtcNow, null, CancellationToken.None);
        }

        (await RunsAsync()).Should().HaveCount(2);
    }

    [Fact]
    public async Task An_automation_pointed_at_another_workflow_runs_that_one_on_each_replica_that_has_loaded_the_change()
    {
        var trigger = await StartThreeAsync(BuiltInTriggerTypes.StateChange, MotionTrigger);
        var other = machine.World.CalleeId;
        await machine.Database.Automations.Where(automation => automation.Id == trigger.AutomationId)
            .ExecuteUpdateAsync(update => update.SetProperty(automation => automation.WorkflowId, other));
        await replicas[0].LoadAutomationsAsync();

        (await FireAsync(replicas[0], trigger)).Should().Be(AutomationFireResult.Started);
        (await FireAsync(replicas[1], trigger)).Should().Be(AutomationFireResult.Started);

        (await RunsAsync()).Select(run => run.WorkflowId).Should().BeEquivalentTo([other, machine.World.WorkflowId]);
    }

    [Fact]
    public async Task A_disabled_automation_starts_no_run_on_each_replica_that_has_loaded_the_change()
    {
        var trigger = await StartThreeAsync(BuiltInTriggerTypes.StateChange, MotionTrigger);
        await machine.Database.Automations.Where(automation => automation.Id == trigger.AutomationId)
            .ExecuteUpdateAsync(update => update.SetProperty(automation => automation.IsEnabled, false));
        await replicas[0].LoadAutomationsAsync();

        (await FireAsync(replicas[0], trigger)).Should().Be(AutomationFireResult.NotStarted);
        (await FireAsync(replicas[1], trigger)).Should().Be(AutomationFireResult.Started);

        (await RunsAsync()).Should().ContainSingle();
    }

    private static Task<AutomationFireResult> FireAsync(AutomationReplica replica, AutomationTrigger trigger) =>
        replica.Fires.FireAsync(
            new AutomationFire(
                trigger.AutomationId, trigger.Id, trigger.TriggerTypeId, trigger.ConfigurationJson, DateTimeOffset.UtcNow, null, null, null),
            CancellationToken.None);

    private async Task<AutomationTrigger> StartThreeAsync(string triggerTypeId, string configurationJson)
    {
        var trigger = await machine.TriggerAsync(machine.World.WorkflowId, triggerTypeId, configurationJson);
        for (var replica = 0; replica < 3; replica++)
        {
            replicas.Add(await AutomationReplica.StartAsync(machine));
        }

        return await machine.Database.AutomationTriggers.AsNoTracking().SingleAsync(row => row.Id == trigger.Id);
    }

    private static Task ReportMotionAsync(AutomationReplica replica, string previous, string current) =>
        replica.States.PublishAsync(
            new DeviceStateSnapshot(Watched, "hall-motion", "{}", DateTimeOffset.UtcNow)
            {
                CanonicalState = new Dictionary<string, string?> { [Motion] = current },
            },
            new DeviceStateWrite(Guid.NewGuid(), 2, key => key == Motion ? (true, previous) : (false, null)),
            CancellationToken.None);

    private async Task<IReadOnlyList<WorkflowExecutionLog>> RunsAsync()
    {
        foreach (var replica in replicas)
        {
            await replica.StopAsync();
        }

        return await machine.FinishedRunsAsync(machine.World.WorkflowId, machine.World.CalleeId);
    }
}
