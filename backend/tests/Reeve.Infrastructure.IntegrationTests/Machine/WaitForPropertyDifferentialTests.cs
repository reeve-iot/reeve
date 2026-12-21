#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class WaitForPropertyDifferentialTests
{
    private const int HangGuardMilliseconds = 240_000;

    private const string Key = "light.brightness";

    private static ReeveWorkflow.Core.Model.WorkflowDefinition Graph(Guid deviceId) => MachineGraphs.Chain(
        new GraphStep("w", "WaitForProperty")
        {
            Config = new Dictionary<string, object?> { ["Predicate"] = "expr:${value} > 20", ["TimeoutSeconds"] = 60 },
            Literals = new Dictionary<string, object?> { ["Target"] = new { deviceId = deviceId.ToString("D"), key = Key } },
            TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
        },
        new GraphStep("after", "recording"));

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData("holds", 50, false, 0, "satisfied", 0)]
    [InlineData("delivered", 10, true, 1, "satisfied", 10)]
    [InlineData("times out", 10, false, 1, "timed_out", 60)]
    public async Task A_wait_for_a_property_is_satisfied_woken_or_times_out_the_same_way_on_both_sides(
        string kind, int brightness, bool delivered, int parks, string waitOutcome, int finishedAtSeconds)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner($"{nameof(A_wait_for_a_property_is_satisfied_woken_or_times_out_the_same_way_on_both_sides)}{kind.Replace(' ', '_')}");
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness);
        var options = new ReeveMachineWorldOptions
        {
            Deliveries = delivered
                ? [new MachineDelivery(ReeveMachineWorlds.T0.AddSeconds(10), $"{lamp:D}/{Key}", Variables: new Dictionary<string, object?> { ["value"] = 30d })]
                : null,
        };

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync(
            kind, effects => ReeveMachinePostgresWorlds.Build(owner, Graph(lamp), effects, options), cut: parks == 1);

        var reference = await new MachineReferenceDriver(ReeveMachinePostgresWorlds.Build(owner, Graph(lamp), new ReeveMachineEffects(), options))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 0, parks: parks);
        reference.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(reference, "w", "Outcome").GetString().Should().Be(waitOutcome);
        reference.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At
            .Should().Be(ReeveMachineWorlds.T0.AddSeconds(finishedAtSeconds));
    }
}
