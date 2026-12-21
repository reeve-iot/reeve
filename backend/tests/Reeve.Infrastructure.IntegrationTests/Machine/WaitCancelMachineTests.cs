#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class WaitCancelMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData("WaitForTrigger")]
    [InlineData("WaitForProperty")]
    [InlineData("WaitTemplate")]
    public async Task A_cancel_while_a_wait_is_parked_ends_the_run_cancelled_with_no_step_for_the_waiting_node(string block)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner($"{nameof(A_cancel_while_a_wait_is_parked_ends_the_run_cancelled_with_no_step_for_the_waiting_node)}{block}");
        var trigger = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 10);
        var wait = block switch
        {
            "WaitForTrigger" => new GraphStep("w", block)
            {
                Config = new Dictionary<string, object?> { ["TriggerIds"] = trigger.ToString("N"), ["TimeoutSeconds"] = 60 },
            },
            "WaitForProperty" => new GraphStep("w", block)
            {
                Config = new Dictionary<string, object?> { ["Predicate"] = "expr:${value} > 20", ["TimeoutSeconds"] = 60 },
                Literals = new Dictionary<string, object?> { ["Target"] = new { deviceId = lamp.ToString("D"), key = "light.brightness" } },
                TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
            },
            _ => new GraphStep("w", block)
            {
                Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 60 },
            },
        };
        var options = new ReeveMachineWorldOptions { Helpers = clock => new HelperTrueFrom(clock, TimeSpan.FromDays(1)) };
        var compiled = await ReeveMachinePostgresWorlds.CompileAsync(owner, MachineGraphs.Chain(wait, new GraphStep("after", "recording")), options);
        var world = ReeveMachinePostgresWorlds.Build(owner, compiled, new ReeveMachineEffects(), options);

        var run = await new MachineReferenceDriver(world).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var parked = run.Steps.Single(step => step.Input is LeafWaits);
        var image = RunImageSerializer.Deserialize(RunImageSerializer.Serialize(parked.Image).Utf8Json);
        var program = world.Compiled.Lower();
        var policy = new MachineLeafRunner(
            ReeveMachineWorlds.BlocksFor(world, options), NullLoggerFactory.Instance, new HelperTrueFrom(world.Time, TimeSpan.FromDays(1)),
            world.Options, world.RecheckInterval, world.Sandbox, world.Compiled.Compilation).PolicyFor(program);

        var cancelled = MachineCore.Apply(program, policy, image, new Cancel(), ReeveMachineWorlds.T0.AddSeconds(10));

        cancelled.Events.OfType<NodeFinished>().Should().BeEmpty();
        cancelled.Events.OfType<NodeLogged>().Should().BeEmpty();
        cancelled.Image.Pending.Should().BeOfType<RunImageNotPending>();
        cancelled.Image.Ending!.Kind.Should().Be(RunImageEndingKind.Cancelled);
    }
}
