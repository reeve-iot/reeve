#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class StartAsAnotherUserMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    private static readonly Guid CalleeId = Guid.Parse("77777777-7777-7777-7777-777777777777");

    private static readonly Guid CalleeVersion = Guid.Parse("88888888-8888-8888-8888-888888888888");

    private sealed record Seed(SeededOwner Owner, Guid User, Guid Device, Guid Trigger);

    private static async Task<Seed> SeedAsync(string name)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(name);
        var user = Guid.NewGuid();
        TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false).SeedUser(user);
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var trigger = await ReeveMachinePostgresWorlds.SeedTriggerAsync(owner.DatabaseName, owner.UserId);
        return new Seed(owner, user, device, trigger);
    }

    private static MachineWorld StartedAs(MachineWorld world, Guid user) => world.WithStart(world.Start with { UserId = user });

    private static GraphStep Probe(string id) => new(id, UserProbeBlock.TypeId);

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task Root_leaves_run_as_the_started_user_before_and_after_a_park_and_callee_leaves_as_the_callee_owner_at_every_cut()
    {
        var seed = await SeedAsync(nameof(Root_leaves_run_as_the_started_user_before_and_after_a_park_and_callee_leaves_as_the_callee_owner_at_every_cut));
        var graph = MachineGraphs.Chain(
            Probe("before"),
            new GraphStep("w", "WaitTemplate")
            {
                Config = new Dictionary<string, object?> { ["Expression"] = "expr:${helper.k} == \"hv\"", ["TimeoutSeconds"] = 20 },
            },
            Probe("after"),
            new GraphStep("call", "SubWorkflow") { Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") } });
        var options = new ReeveMachineWorldOptions
        {
            ExtraBlocks = [new UserProbeBlock()],
            Helpers = clock => new HelperTrueFrom(clock, TimeSpan.FromSeconds(12)),
            Callees = [new ReeveMachineCallee(CalleeId, CalleeVersion, MachineGraphs.Chain(Probe("inCallee")))],
        };
        var compiled = await ReeveMachinePostgresWorlds.CompileAsync(seed.Owner, graph, options);
        MachineWorld Build(ReeveMachineEffects effects) => StartedAs(ReeveMachinePostgresWorlds.Build(seed.Owner, compiled, effects, options), seed.User);

        var cut = await MachineHarness.CutAnywhereAsync(new MachineScenario("probes", () => Build(new ReeveMachineEffects())));
        var run = await new MachineReferenceDriver(Build(new ReeveMachineEffects())).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "before", "UserId").GetString().Should().Be(seed.User.ToString("D"));
        ReeveMachineChecks.OutputOf(run, "after", "UserId").GetString().Should().Be(seed.User.ToString("D"));
        ReeveMachineChecks.OutputOf(run, "inCallee", "UserId").GetString().Should().Be(seed.Owner.UserId.ToString("D"));
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_device_read_fails_not_found_for_a_user_outside_the_household_and_completes_for_the_owner()
    {
        var seed = await SeedAsync(nameof(A_device_read_fails_not_found_for_a_user_outside_the_household_and_completes_for_the_owner));
        var graph = MachineGraphs.Chain(new GraphStep("get", "GetProperty")
        {
            Literals = new Dictionary<string, object?> { ["Target"] = new { deviceId = seed.Device.ToString("D"), key = "light.brightness" } },
            TypeArguments = new Dictionary<string, string> { ["T"] = "Number" },
        });
        MachineWorld Build(Guid user) => StartedAs(ReeveMachinePostgresWorlds.Build(seed.Owner, graph, new ReeveMachineEffects()), user);

        var asUser = await new MachineReferenceDriver(Build(seed.User)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var asOwner = await new MachineReferenceDriver(Build(seed.Owner.UserId)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        asUser.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Code.Should().Be("device.not-found");
        asOwner.Outcome.Should().BeOfType<MachineOutcome.Completed>();
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_wait_for_a_trigger_is_refused_for_a_user_who_does_not_own_it_and_parks_for_its_owner()
    {
        var seed = await SeedAsync(nameof(A_wait_for_a_trigger_is_refused_for_a_user_who_does_not_own_it_and_parks_for_its_owner));
        var graph = MachineGraphs.Chain(new GraphStep("w", "WaitForTrigger")
        {
            Config = new Dictionary<string, object?> { ["TriggerIds"] = seed.Trigger.ToString("N"), ["TimeoutSeconds"] = 60 },
        });
        MachineWorld Build(Guid user) => StartedAs(ReeveMachinePostgresWorlds.Build(seed.Owner, graph, new ReeveMachineEffects()), user);

        var asUser = await new MachineReferenceDriver(Build(seed.User)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);
        var asOwner = await new MachineReferenceDriver(Build(seed.Owner.UserId)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        asUser.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Message
            .Should().Contain($"Trigger '{seed.Trigger:D}' is not a trigger of this workflow owner's automations.");
        asUser.Events.OfType<NodeWaiting>().Should().BeEmpty();
        asOwner.Events.OfType<NodeWaiting>().Should().ContainSingle();
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task The_link_gate_is_asked_about_the_root_owner_whoever_started_the_run()
    {
        var seed = await SeedAsync(nameof(The_link_gate_is_asked_about_the_root_owner_whoever_started_the_run));
        var graph = MachineGraphs.Chain(new GraphStep("call", "SubWorkflow") { Config = new Dictionary<string, object?> { ["WorkflowId"] = CalleeId.ToString("D") } });
        var options = new ReeveMachineWorldOptions
        {
            Callees = [new ReeveMachineCallee(CalleeId, CalleeVersion, MachineGraphs.Chain(new GraphStep("inner", "recording")))],
        };
        var effects = new ReeveMachineEffects();

        var run = await new MachineReferenceDriver(StartedAs(ReeveMachinePostgresWorlds.Build(seed.Owner, graph, effects, options), seed.User))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        effects.Gate.Asked.Should().ContainSingle().Which.RootOwnerId.Should().Be(seed.Owner.UserId);
    }
}
