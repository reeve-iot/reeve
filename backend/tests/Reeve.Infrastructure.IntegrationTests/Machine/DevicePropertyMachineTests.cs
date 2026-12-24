using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class DevicePropertyMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    private const string Key = "light.brightness";

    private static readonly CanonicalUnmappedProperty[] Unmapped = [new("vendor.mode", UnmappedPropertyValueType.String, "eco", "Mode", null, true)];

    private static Dictionary<string, object?> Target(Guid deviceId) =>
        new() { ["Target"] = new { deviceId = deviceId.ToString("D"), key = Key } };

    private static readonly Dictionary<string, string> Number = new() { ["T"] = "Number" };

    private static GraphStep Set(string id, Guid deviceId)
    {
        var literals = Target(deviceId);
        literals["Value"] = 80d;
        return new GraphStep(id, "SetProperty") { Literals = literals, TypeArguments = Number };
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_property_read_returns_the_stored_value_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_property_read_returns_the_stored_value_at_every_cut));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var graph = MachineGraphs.Chain(new GraphStep("get", "GetProperty") { Literals = Target(device), TypeArguments = Number });
        var scenario = new MachineScenario("get property",
            () => ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "get", "Value").GetDouble().Should().Be(50d);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_raw_property_read_returns_the_vendor_value_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_raw_property_read_returns_the_vendor_value_at_every_cut));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50, unmapped: Unmapped);
        var graph = MachineGraphs.Chain(new GraphStep("raw", "GetRawDeviceProperty")
        {
            Config = new Dictionary<string, object?> { ["PropertyKey"] = "vendor.mode" },
            Literals = new Dictionary<string, object?> { ["Device"] = device.ToString("D") },
        });
        var scenario = new MachineScenario("get raw property",
            () => ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "raw", "Value").GetString().Should().Be("eco");
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_property_write_sends_its_command_once_in_an_uninterrupted_run_and_in_every_world()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_property_write_sends_its_command_once_in_an_uninterrupted_run_and_in_every_world));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var literals = Target(device);
        literals["Value"] = 80d;
        var graph = MachineGraphs.Chain(new GraphStep("set", "SetProperty") { Literals = literals, TypeArguments = Number }, new GraphStep("after", "recording"));
        var worlds = new List<ReeveMachineEffects>();
        var scenario = new MachineScenario("set property", () =>
        {
            var effects = new ReeveMachineEffects();
            worlds.Add(effects);
            return ReeveMachinePostgresWorlds.Build(owner, graph, effects);
        });

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var reference = new ReeveMachineEffects();
        var run = await new MachineReferenceDriver(ReeveMachinePostgresWorlds.Build(owner, graph, reference)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        reference.CanonicalCommandCount.Should().Be(1);
        ReeveMachineChecks.OutputOf(run, "set", "Status").GetString().Should().Be("Completed");
        worlds.Should().OnlyContain(effects => effects.CanonicalCommandCount == 1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_property_write_sends_the_value_its_node_configuration_holds()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_property_write_sends_the_value_its_node_configuration_holds));
        var device = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var graph = MachineGraphs.Chain(new GraphStep("set", "SetProperty")
        {
            Literals = Target(device),
            Config = new Dictionary<string, object?> { ["Value"] = 80d },
            TypeArguments = Number,
        });
        var effects = new ReeveMachineEffects();

        var run = await new MachineReferenceDriver(ReeveMachinePostgresWorlds.Build(owner, graph, effects)).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        await effects.Devices.Received(1).SendCanonicalCommandAsync(
            Arg.Any<Guid>(), device,
            Arg.Is<CanonicalDeviceCommandRequest>(request => request.Values.Single() == DeviceCommandValue.Number(Key, 80)),
            Arg.Any<CancellationToken>());
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task Reads_that_feed_a_branch_and_a_write_send_one_command_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(Reads_that_feed_a_branch_and_a_write_send_one_command_at_every_cut));
        var room = Guid.NewGuid();
        TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false).SeedRoom(room, Guid.NewGuid());
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50, roomId: room, unmapped: Unmapped);
        var graph = MachineGraphs.Chain(
            new GraphStep("rooms", "GetRooms"),
            new GraphStep("devices", "GetDevices"),
            new GraphStep("get", "GetProperty") { Literals = Target(lamp), TypeArguments = Number },
            new GraphStep("raw", "GetRawDeviceProperty")
            {
                Config = new Dictionary<string, object?> { ["PropertyKey"] = "vendor.mode" },
                Literals = new Dictionary<string, object?> { ["Device"] = lamp.ToString("D") },
            },
            MachineGraphs.IfElse("if", "expr:${previous.get.Value} > 20", MachineGraphs.Body(Set("set", lamp)), MachineGraphs.Body()));

        var run = await ReeveMachinePostgresWorlds.RecordAsync(
            "device reads and a write", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects), cut: true);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.CanonicalCommandCount.Should().Be(1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_loop_of_writes_sends_two_commands_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_loop_of_writes_sends_two_commands_at_every_cut));
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var graph = MachineGraphs.Chain(MachineGraphs.ForLoop("loop", 2, MachineGraphs.Body(Set("set", lamp))));

        var run = await ReeveMachinePostgresWorlds.RecordAsync(
            "loop of writes", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects), cut: true);

        run.Record.Outcome.Should().StartWith("completed:");
        run.Effects.CanonicalCommandCount.Should().Be(2);
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(NodeErrorPolicy.FailWorkflow)]
    [InlineData(NodeErrorPolicy.ContinueWithDefault)]
    public async Task A_device_hidden_from_the_owner_is_not_found_under_each_error_policy(NodeErrorPolicy policy)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner($"{nameof(A_device_hidden_from_the_owner_is_not_found_under_each_error_policy)}{policy}", memberOfTheHousehold: false);
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var graph = MachineGraphs.Chain(new GraphStep("get", "GetProperty")
        {
            Literals = Target(lamp),
            TypeArguments = Number,
            ErrorPolicy = new NodeErrorConfig(policy, policy == NodeErrorPolicy.ContinueWithDefault ? "{\"Value\":0}" : null),
        });

        var reference = await new MachineReferenceDriver(ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        if (policy == NodeErrorPolicy.FailWorkflow)
        {
            reference.Outcome.Should().BeOfType<MachineOutcome.Failed>().Which.Failure.Code.Should().Be("device.not-found");
        }
        else
        {
            reference.Outcome.Should().BeOfType<MachineOutcome.Completed>();
            using var error = System.Text.Json.JsonDocument.Parse(
                reference.Events.OfType<NodeFinished>().Single(finished => finished.Node.NodeId == "get").Error!.ErrorJson);
            error.RootElement.GetProperty("message").GetString().Should().Be($"Device '{lamp:D}' was not found.");
            error.RootElement.GetProperty("caughtBy").GetString().Should().Be("errorPolicy");
            reference.Events.OfType<NodeLogged>().Should().Contain(logged => logged.Node.NodeId == "get" && logged.Message.Contains($"Device '{lamp:D}' was not found."));
        }
    }
}
