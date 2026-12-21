#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class HelperBlockDifferentialTests
{
    private const int HangGuardMilliseconds = 240_000;

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_helper_set_and_incremented_ends_with_the_same_value_on_both_sides_and_in_the_reference_run()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_helper_set_and_incremented_ends_with_the_same_value_on_both_sides_and_in_the_reference_run));
        var helperId = ReeveMachinePostgresWorlds.SeedHelper(owner.DatabaseName, HelperType.Counter, "0", owner.UserId);
        var helpers = new ReeveMachineHelpers(owner.DatabaseName, helperId, "0");
        var graph = MachineGraphs.Chain(
            new GraphStep("set", "SetHelperValue")
            {
                Config = new Dictionary<string, object?> { ["HelperId"] = helperId.ToString("D") },
                Literals = new Dictionary<string, object?> { ["Value"] = 5 },
                TypeArguments = new Dictionary<string, string> { ["T"] = "Int" },
            },
            new GraphStep("inc", "IncrementHelper")
            {
                Config = new Dictionary<string, object?> { ["HelperId"] = helperId.ToString("D") },
                Literals = new Dictionary<string, object?> { ["Delta"] = 3 },
            },
            new GraphStep("after", "recording"));
        MachineWorld Build(ReeveMachineEffects effects)
        {
            helpers.BeginWorld();
            return ReeveMachinePostgresWorlds.Build(owner, graph, effects, new ReeveMachineWorldOptions { Configure = helpers.Register });
        }

        var run = await ReeveMachineChecks.DifferentialAsync(nameof(A_helper_set_and_incremented_ends_with_the_same_value_on_both_sides_and_in_the_reference_run), Build);
        helpers.CloseWorld();
        var sides = helpers.Finished.ToList();
        var reference = await new MachineReferenceDriver(Build(new ReeveMachineEffects())).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        helpers.CloseWorld();
        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario("helper cut", () => Build(new ReeveMachineEffects())));

        ReeveMachineChecks.AssertWalk(run.Report);
        reference.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        cut.Cuts.Should().BeGreaterThan(0);
        sides.Should().HaveCount(2).And.OnlyContain(value => value == helpers.Finished[2]);
        helpers.Finished[2].Should().Be("8");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_template_on_a_stored_helper_that_is_already_true_is_satisfied_at_the_first_instant_on_both_sides()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_template_on_a_stored_helper_that_is_already_true_is_satisfied_at_the_first_instant_on_both_sides));
        var helperId = ReeveMachinePostgresWorlds.SeedHelper(owner.DatabaseName, HelperType.Boolean, "true", owner.UserId);
        var graph = MachineGraphs.Chain(
            new GraphStep("w", "WaitTemplate")
            {
                Config = new Dictionary<string, object?> { ["Expression"] = $"expr:${{helper.h{helperId:N}}}", ["TimeoutSeconds"] = 20 },
            },
            new GraphStep("after", "recording"));
        var options = new ReeveMachineWorldOptions { Helpers = ReeveMachinePostgresWorlds.HelpersOver(owner) };
        var compiled = await ReeveMachinePostgresWorlds.CompileAsync(owner, graph, options);
        MachineWorld Build(ReeveMachineEffects effects) => ReeveMachinePostgresWorlds.Build(owner, compiled, effects, options);

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync("stored helper template", Build, cut: false);
        var reference = await new MachineReferenceDriver(Build(new ReeveMachineEffects())).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        ReeveMachineChecks.AssertEngine(run.Report, calls: 0, parks: 1);
        reference.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "w").At.Should().Be(ReeveMachineWorlds.T0);
    }
}
