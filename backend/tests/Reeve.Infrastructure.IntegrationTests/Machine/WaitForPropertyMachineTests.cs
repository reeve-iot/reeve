#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class WaitForPropertyMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    private const string Key = "light.brightness";

    private static GraphStep Wait(Guid deviceId) => new("w", "WaitForProperty")
    {
        Config = new Dictionary<string, object?> { ["Predicate"] = "expr:${value} > 20", ["TimeoutSeconds"] = 60 },
        Literals = new Dictionary<string, object?> { ["Target"] = new { deviceId = deviceId.ToString("D"), key = Key } },
        TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
    };

    private static ReeveWorkflow.Core.Model.WorkflowDefinition Graph(Guid deviceId) =>
        MachineGraphs.Chain(Wait(deviceId), new GraphStep("after", "recording"));

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_state_that_already_holds_completes_the_node_without_a_wait()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_state_that_already_holds_completes_the_node_without_a_wait));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var scenario = new MachineScenario("property holds",
            () => ReeveMachinePostgresWorlds.Build(owner, Graph(device), new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        run.Events.OfType<NodeWaiting>().Should().BeEmpty();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_delivery_on_the_device_property_key_with_a_satisfying_value_resumes_the_wait()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_delivery_on_the_device_property_key_with_a_satisfying_value_resumes_the_wait));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var options = new ReeveMachineWorldOptions
        {
            Deliveries =
            [
                new MachineDelivery(
                    ReeveMachineWorlds.T0.AddSeconds(10), $"{device:D}/{Key}", Variables: new Dictionary<string, object?> { ["value"] = 30d }),
            ],
        };
        var scenario = new MachineScenario("property delivered",
            () => ReeveMachinePostgresWorlds.Build(owner, Graph(device), new ReeveMachineEffects(), options));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        ReeveMachineChecks.ResumesInsideAWait(cut).Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "w", "Outcome").GetString().Should().Be("satisfied");
        ReeveMachineChecks.OutputOf(run, "w", "Value").GetDouble().Should().Be(30d);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_state_that_never_holds_times_out_after_exactly_the_timeout_seconds()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_state_that_never_holds_times_out_after_exactly_the_timeout_seconds));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var scenario = new MachineScenario("property timed out",
            () => ReeveMachinePostgresWorlds.Build(owner, Graph(device), new ReeveMachineEffects()));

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
    public async Task A_device_hidden_from_the_owner_fails_the_node()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_device_hidden_from_the_owner_fails_the_node), memberOfTheHousehold: false);
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);

        var scenario = new MachineScenario("device hidden from the owner",
            () => ReeveMachinePostgresWorlds.Build(owner, Graph(device), new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Should().Match<MachineFailure>(
            failure => failure.Code == "device.not-found" && failure.Message.Contains($"Device '{device:D}' was not found."));
        run.Events.OfType<NodeWaiting>().Should().BeEmpty();
    }
}
