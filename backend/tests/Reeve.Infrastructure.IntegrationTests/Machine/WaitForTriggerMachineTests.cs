using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class WaitForTriggerMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    private static GraphStep Wait(Guid triggerId) => new("w", "WaitForTrigger")
    {
        Config = new Dictionary<string, object?> { ["TriggerIds"] = triggerId.ToString("D"), ["TimeoutSeconds"] = 60 },
    };

    private static ReeveMachineWorldOptions Delivered(Guid triggerId) => new()
    {
        Deliveries = [new MachineDelivery(ReeveMachineWorlds.T0.AddSeconds(10), triggerId.ToString("D"), new Dictionary<string, object?> { ["triggerData"] = new Dictionary<string, object?> { ["door"] = "open" } })],
    };

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_delivery_naming_the_trigger_satisfies_the_wait_with_the_trigger_data_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_delivery_naming_the_trigger_satisfies_the_wait_with_the_trigger_data_at_every_cut));
        var trigger = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var graph = MachineGraphs.Chain(Wait(trigger), new GraphStep("after", "recording"));
        var scenario = new MachineScenario("trigger satisfied",
            () => ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects(), Delivered(trigger)));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        ReeveMachineChecks.ResumesInsideAWait(cut).Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(10));
        ReeveMachineChecks.OutputOf(run, "w", "TriggerData").GetProperty("door").GetString().Should().Be("open");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task Without_a_delivery_the_wait_times_out_after_exactly_the_timeout_seconds()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(Without_a_delivery_the_wait_times_out_after_exactly_the_timeout_seconds));
        var trigger = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var graph = MachineGraphs.Chain(Wait(trigger), new GraphStep("after", "recording"));
        var scenario = new MachineScenario("trigger timed out",
            () => ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        ReeveMachineChecks.ResumesInsideAWait(cut).Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("timed_out");
        run.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(60));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_trigger_of_another_owner_fails_the_node_and_the_run_does_not_wait()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_trigger_of_another_owner_fails_the_node_and_the_run_does_not_wait));
        var otherUser = Guid.NewGuid();
        TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false).SeedUser(otherUser);
        var foreign = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, otherUser);
        var graph = MachineGraphs.Chain(Wait(foreign), new GraphStep("after", "recording"));

        var scenario = new MachineScenario("trigger of another owner",
            () => ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message
            .Should().Contain($"Trigger '{foreign:D}' is not a trigger of this workflow owner's automations.");
        run.Events.OfType<NodeWaiting>().Should().BeEmpty();
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_delivery_for_the_second_listed_trigger_wakes_the_wait_and_the_block_after_it_runs_once()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_delivery_for_the_second_listed_trigger_wakes_the_wait_and_the_block_after_it_runs_once));
        var first = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var second = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var set = new GraphStep("set", "SetProperty")
        {
            Literals = new Dictionary<string, object?> { ["Target"] = new { deviceId = lamp.ToString("D"), key = "light.brightness" }, ["Value"] = 80d },
            TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
        };
        var wait = new GraphStep("w", "WaitForTrigger")
        {
            Config = new Dictionary<string, object?> { ["TriggerIds"] = $"{first:N},{second:N}".ToUpperInvariant(), ["TimeoutSeconds"] = 60 },
        };
        var graph = MachineGraphs.Chain(wait, set, new GraphStep("after", "recording"));

        var run = await ReeveMachinePostgresWorlds.RecordAsync(
            "second trigger", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects, Delivered(second)), cut: true);
        var reference = await new MachineReferenceDriver(ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects(), Delivered(second)))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.CanonicalCommandCount.Should().Be(1);
        ReeveMachineChecks.OutputOf(reference, "w", "Outcome").GetString().Should().Be("satisfied");
        reference.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(10));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_trigger_delivered_to_a_wait_in_a_callee_wakes_the_callee_and_then_the_caller()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_trigger_delivered_to_a_wait_in_a_callee_wakes_the_callee_and_then_the_caller));
        var trigger = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var calleeId = Guid.NewGuid();
        var graph = MachineGraphs.Chain(
            new GraphStep("call", "SubWorkflow") { Config = new Dictionary<string, object?> { ["WorkflowId"] = calleeId.ToString("D") } },
            new GraphStep("after", "recording"));
        var callee = MachineGraphs.Chain(Wait(trigger), new GraphStep("inner", "recording"));
        var options = Delivered(trigger) with { Callees = [new ReeveMachineCallee(calleeId, Guid.NewGuid(), callee)] };

        var run = await ReeveMachinePostgresWorlds.RecordAsync(
            "trigger in a callee", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects, options), cut: true);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Record.Steps.Should().Contain(step => step.StartsWith("attempt 1, call 0: inner|", StringComparison.Ordinal))
            .And.Contain(step => step.StartsWith("attempt 1: after|", StringComparison.Ordinal));
    }
}
