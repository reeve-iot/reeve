using Reeve.Infrastructure.IntegrationTests.Devices.ModelFindings;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class DeviceModelEventTests : IAsyncLifetime
{
    private DeviceRemovedWorld world = null!;

    public async ValueTask InitializeAsync() => world = await DeviceRemovedWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_finding_raises_its_alert_with_the_next_delivery_after_the_first_one_failed()
    {
        var device = await world.AddDeviceAsync();
        world.Faults.FailOnce();

        await using (var scope = world.Main.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var reference = new DeviceReference("scene", Guid.NewGuid(), "action:one", device.Id, "light.isOn", null, null,
                DeviceReferenceKind.Write);
            await new TestScan(db, scope.ServiceProvider.GetRequiredService<IBusinessEvents>()).ReconcileDeviceAsync(
                device.Id,
                (_, _) => Task.FromResult(new DeviceModelFindingEvaluation(new HashSet<DeviceModelReferenceKey>(),
                    [new DeviceModelFindingProposal(reference, "device.capability.missing", FindingSeverity.Error, "Missing")],
                    ScanScope.Complete)),
                null, DeviceRemovedWorld.Now, HoldSettling.PlaceAndLift, CancellationToken.None);
        }

        await world.Changes.NextAsync();
        (await world.AlertOpenAsync(device.Id)).Should().BeTrue();
        world.Faults.Failed.Should().Be(1);
        await world.AllDeliveredAsync();
    }
}
