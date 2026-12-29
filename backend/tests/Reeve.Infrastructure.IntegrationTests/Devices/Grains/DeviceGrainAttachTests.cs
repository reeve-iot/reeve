using AwesomeAssertions;
using Orleans;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using ReeveWorkflow.Core.Hosting;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class DeviceGrainAttachTests : IAsyncLifetime
{
    private WorkflowRunWorld world = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (world is not null)
        {
            await world.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_run_that_attaches_after_its_park_is_resumed_with_the_value_reported_before_it_parked()
    {
        var device = PropertyWaitBlock.Device;
        world = await WorkflowRunWorld.StartAsync(0, [("w", PropertyWaitBlock.BrightnessTypeId)], new WorkflowRunWorldSettings
        {
            Services = services => DeviceRows.AddDeviceWaits(services, world.Cluster.ConnectionString),
        });
        var source = (await DeviceRows.AddDeviceAsync(world.Cluster.ConnectionString, device, [null]))[0];
        await world.Cluster.AddSiloAsync();
        var reported = await world.Cluster.Silos[0].Grains.GetGrain<IDeviceGrain>(device).ReportAsync(
            [new DeviceReport(source, null, LiveDeviceWorld.Json(TestLamps.Light(brightness: 70)), DeviceRows.Start, null, [PropertyWaitBlock.Brightness])]);
        var id = await world.AdmitAsync();

        await world.Grain(world.Cluster.Silos[0], id).Run();
        var finished = await world.FinishedAsync(id);

        reported.Should().ContainSingle().Which.Should().BeOfType<DeviceReportAnswer.Accepted>();
        finished.Outcome.Should().Be(MachineRunOutcome.Completed);
        world.Board.Resumed.Should().ContainSingle().Which.Should().Contain("\"value\":70");
    }
}
