#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Infrastructure.Automations;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class WaitForTriggerDifferentialTests
{
    private const int HangGuardMilliseconds = 240_000;

    private const int MaxPayloadValueBytes = 65_536;

    private static readonly Guid CalleeId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private static readonly Guid CalleeVersion = Guid.Parse("88888888-8888-8888-8888-888888888888");

    private static GraphStep Wait(string triggerIds, int timeoutSeconds) => new("w", "WaitForTrigger")
    {
        Config = new Dictionary<string, object?> { ["TriggerIds"] = triggerIds, ["TimeoutSeconds"] = timeoutSeconds },
    };

    private static MachineDelivery Delivery(Guid triggerId, int seconds) => new(
        ReeveMachineWorlds.T0.AddSeconds(seconds),
        triggerId.ToString("D"),
        TriggerSyncRunner.BuildTriggerWakeData(
            triggerId, new Dictionary<string, object?> { ["door"] = "open" }, ReeveMachineWorlds.T0.AddSeconds(seconds), MaxPayloadValueBytes));

    private static GraphStep Set(Guid deviceId) => new("set", "SetProperty")
    {
        Literals = new Dictionary<string, object?>
        {
            ["Target"] = new { deviceId = deviceId.ToString("D"), key = "light.brightness" },
            ["Value"] = 80d,
        },
        TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
    };

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData("delivered on the second trigger", 1)]
    [InlineData("times out", 1)]
    [InlineData("foreign trigger", 0)]
    [InlineData("zero timeout", 0)]
    public async Task A_wait_for_a_trigger_is_woken_times_out_or_is_refused_the_same_way_on_both_sides(string kind, int parks)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner($"{nameof(A_wait_for_a_trigger_is_woken_times_out_or_is_refused_the_same_way_on_both_sides)}{kind.Replace(' ', '_')}");
        var first = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var second = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var stranger = Guid.NewGuid();
        TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false).SeedUser(stranger);
        var foreign = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, stranger);
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var triggers = kind == "foreign trigger" ? foreign.ToString("N").ToUpperInvariant() : $"{first:N},{second:N}".ToUpperInvariant();
        var graph = MachineGraphs.Chain(Wait(triggers, kind == "zero timeout" ? 0 : 60), Set(lamp), new GraphStep("after", "recording"));
        var options = new ReeveMachineWorldOptions { Deliveries = kind == "delivered on the second trigger" ? [Delivery(second, 10)] : null };

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync(
            kind, effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects, options), cut: parks == 1);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 0, parks: parks);
        run.Machine.CanonicalCommandCount.Should().Be(run.OneX.CanonicalCommandCount);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_trigger_delivered_to_a_wait_in_a_callee_wakes_the_callee_and_then_the_caller_on_both_sides()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_trigger_delivered_to_a_wait_in_a_callee_wakes_the_callee_and_then_the_caller_on_both_sides));
        var trigger = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var graph = MachineGraphs.Chain(
            new GraphStep("call", "SubWorkflow") { Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") } },
            new GraphStep("after", "recording"));
        var callee = MachineGraphs.Chain(Wait(trigger.ToString("N").ToUpperInvariant(), 20), new GraphStep("inner", "recording"));
        var options = new ReeveMachineWorldOptions
        {
            Callees = [new ReeveMachineCallee(CalleeId, CalleeVersion, callee)],
            Deliveries = [Delivery(trigger, 10)],
        };

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync(
            "trigger in a callee", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects, options), cut: true);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 1, parks: 2);
    }
}
