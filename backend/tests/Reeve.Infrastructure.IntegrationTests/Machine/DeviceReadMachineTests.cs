#pragma warning disable RWMACHINE001
using AwesomeAssertions;
using Reeve.Tests.Shared;
using ReeveWorkflow.Machine;
using ReeveWorkflow.Machine.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Machine;

[Collection("InfrastructureIntegration")]
public sealed class DeviceReadMachineTests
{
    private const int HangGuardMilliseconds = 240_000;

    [Fact(Timeout = HangGuardMilliseconds)]
    public async Task Reading_rooms_and_devices_the_owner_may_see_passes_cut_anywhere_and_completes()
    {
        var owner = ReeveMachinePostgresWorlds.SeedOwner(nameof(Reading_rooms_and_devices_the_owner_may_see_passes_cut_anywhere_and_completes));
        var room = Guid.NewGuid();
        var db = TestDbContextFactory.Create(owner.DatabaseName, ensureFresh: false, ensureCreated: false);
        db.SeedRoom(room, Guid.NewGuid());
        var lamp = ReeveMachinePostgresWorlds.SeedLight(owner.DatabaseName, brightness: 50, roomId: room);
        var graph = MachineGraphs.Chain(new GraphStep("rooms", "GetRooms"), new GraphStep("devices", "GetDevices"));
        var scenario = new MachineScenario("device reads",
            () => ReeveMachinePostgresWorlds.Build(owner, graph, new ReeveMachineEffects()));

        var cut = await MachineHarness.CutAnywhereAsync(scenario);
        var run = await new MachineReferenceDriver(scenario.Create()).RunAsync(cancellationToken: TestContext.Current.CancellationToken);

        cut.Cuts.Should().BeGreaterThan(0);
        run.Outcome.Should().BeOfType<MachineOutcome.Completed>();
        ReeveMachineChecks.OutputOf(run, "rooms", "Rooms").GetRawText().Should().Contain(room.ToString("D"));
        ReeveMachineChecks.OutputOf(run, "devices", "Devices").GetRawText().Should().Contain(lamp.ToString("D"));
    }
}
