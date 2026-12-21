#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class DeviceBlockDifferentialTests
{
    private const int HangGuardMilliseconds = 240_000;

    private const string Key = "light.brightness";

    private static readonly Dictionary<string, string> Number = new() { ["T"] = "Number" };

    private static readonly CanonicalUnmappedProperty[] Unmapped = [new("vendor.mode", UnmappedPropertyValueType.String, "eco", "Mode", null, true)];

    private static Dictionary<string, object?> Target(Guid deviceId) =>
        new() { ["Target"] = new { deviceId = deviceId.ToString("D"), key = Key } };

    private static GraphStep Set(string id, Guid deviceId)
    {
        var literals = Target(deviceId);
        literals["Value"] = 80d;
        return new GraphStep(id, "SetProperty") { Literals = literals, TypeArguments = Number };
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task Reads_that_feed_a_branch_and_a_write_do_the_same_on_both_sides_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(Reads_that_feed_a_branch_and_a_write_do_the_same_on_both_sides_at_every_cut));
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

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync(
            "device reads and a write", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects), cut: true);

        ReeveMachineChecks.AssertWalk(run.Report);
        run.Machine.CanonicalCommandCount.Should().Be(1);
        run.OneX.CanonicalCommandCount.Should().Be(1);
    }

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task A_loop_of_writes_sends_two_commands_on_each_side_at_every_cut()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_loop_of_writes_sends_two_commands_on_each_side_at_every_cut));
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var graph = MachineGraphs.Chain(MachineGraphs.ForLoop("loop", 2, MachineGraphs.Body(Set("set", lamp))));

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync(
            "loop of writes", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects), cut: true);

        ReeveMachineChecks.AssertWalk(run.Report);
        run.Machine.CanonicalCommandCount.Should().Be(2);
        run.OneX.CanonicalCommandCount.Should().Be(2);
    }

    [Theory(Timeout = HangGuardMilliseconds)]
    [InlineData(NodeErrorPolicy.FailWorkflow)]
    [InlineData(NodeErrorPolicy.ContinueWithDefault)]
    public async Task A_device_hidden_from_the_owner_is_not_found_on_both_sides(NodeErrorPolicy policy)
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner($"{nameof(A_device_hidden_from_the_owner_is_not_found_on_both_sides)}{policy}", memberOfTheHousehold: false);
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50);
        var graph = MachineGraphs.Chain(new GraphStep("get", "GetProperty")
        {
            Literals = Target(lamp),
            TypeArguments = Number,
            ErrorPolicy = new NodeErrorConfig(policy, policy == NodeErrorPolicy.ContinueWithDefault ? "{\"Value\":0}" : null),
        });

        var run = await ReeveMachinePostgresWorlds.DifferentialAsync(
            $"hidden device {policy}", effects => ReeveMachinePostgresWorlds.Build(owner, graph, effects), cut: false);
        var reference = await new MachineReferenceDriver(ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()))
            .RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        ReeveMachineChecks.AssertWalk(run.Report);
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
