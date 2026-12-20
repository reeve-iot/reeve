#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class HelperMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    private static async Task<(MachineCutReport Cut, IReadOnlyList<string> Values, string Reference, MachineDriveResult Run)> RunAsync(
        string name, HelperType type, string initial, Func<Guid, GraphStep> step, CancellationToken cancellationToken)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(name);
        var helperId = ReeveMachinePostgresWorlds.SeedHelper(owner.DatabaseName, type, initial, owner.UserId);
        var helpers = new ReeveMachineHelpers(owner.DatabaseName, helperId, initial);
        var graph = MachineGraphs.Chain(step(helperId));
        var scenario = new MachineScenario(name, () =>
        {
            helpers.BeginWorld();
            return ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects(), new ReeveMachineWorldOptions { Configure = helpers.Register });
        });

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: cancellationToken);
        helpers.CloseWorld();
        return (cut, helpers.Finished[..^1], helpers.Finished[^1], run);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_helper_value_is_written_by_an_uninterrupted_run_and_by_every_world_that_finishes()
    {
        var (cut, values, reference, run) = await RunAsync(
            nameof(A_helper_value_is_written_by_an_uninterrupted_run_and_by_every_world_that_finishes),
            HelperType.Boolean,
            "false",
            helperId => new GraphStep("set", "SetHelperValue")
            {
                Config = new Dictionary<string, object?> { ["HelperId"] = helperId.ToString("D") },
                Literals = new Dictionary<string, object?> { ["Value"] = true },
                TypeArguments = new Dictionary<string, string> { ["T"] = "Boolean" },
            },
            TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.Should().Be("true");
        ReeveMachineChecks.OutputOf(run, "set", "ValueJson").GetString().Should().Be("true");
        values.Should().OnlyContain(value => value == "true");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_counter_moves_by_its_delta_once_in_an_uninterrupted_run_and_never_twice_in_a_world_the_harness_cut()
    {
        var (cut, values, reference, run) = await RunAsync(
            nameof(A_counter_moves_by_its_delta_once_in_an_uninterrupted_run_and_never_twice_in_a_world_the_harness_cut),
            HelperType.Counter,
            "0",
            helperId => new GraphStep("inc", "IncrementHelper")
            {
                Config = new Dictionary<string, object?> { ["HelperId"] = helperId.ToString("D") },
                Literals = new Dictionary<string, object?> { ["Delta"] = 3 },
            },
            TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.Should().Be("3");
        cut.CrashCuts.Should().BeGreaterThan(0);
        var untouched = ReeveMachineChecks.WorldsWithoutEffect(cut);
        values.Count(value => value == "0").Should().Be(untouched);
        values.Count(value => value == "3").Should().Be(values.Count - untouched);
    }
}
