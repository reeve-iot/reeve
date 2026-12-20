#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Tests.Shared;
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
    public async Task A_property_write_sends_its_command_once_in_an_uninterrupted_run_and_at_least_once_in_every_world()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(A_property_write_sends_its_command_once_in_an_uninterrupted_run_and_at_least_once_in_every_world));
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
        worlds.Should().OnlyContain(effects => effects.CanonicalCommandCount >= 1);
    }
}
