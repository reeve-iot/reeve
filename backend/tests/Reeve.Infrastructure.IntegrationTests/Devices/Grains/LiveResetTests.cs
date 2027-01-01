using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveResetTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task A_merge_leaves_the_old_devices_grain_without_the_moved_source()
    {
        var target = await SeedAsync(10);
        var moved = await SeedAsync(20);
        await world.ReportAsync(moved, TestLamps.Light(brightness: 30));

        await ChangeAsync(service => service.MergeAsync(target.DeviceId, moved.DeviceId));

        (await HeldSourcesAsync(moved.DeviceId, moved.SourceId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_detach_leaves_the_old_devices_grain_without_the_detached_source()
    {
        var (device, second) = await SeedWithTwoSourcesAsync();

        await ChangeAsync(service => service.DetachSourceAsync(device.DeviceId, second));

        (await HeldSourcesAsync(device.DeviceId, second)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_removal_leaves_the_devices_grain_without_the_source()
    {
        var (device, second) = await SeedWithTwoSourcesAsync();

        await ChangeAsync(service => service.RemoveSourceAsync(second));

        (await HeldSourcesAsync(device.DeviceId, second)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_removal_resets_the_devices_grain()
    {
        var device = await SeedAsync(10);
        await world.ReportAsync(device, TestLamps.Light(brightness: 30));

        await ChangeAsync(service => service.RemoveAsync(device.DeviceId));

        (await HeldSourcesAsync(device.DeviceId, device.SourceId)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_move_that_is_rolled_back_resets_nothing()
    {
        var (device, second) = await SeedWithTwoSourcesAsync();
        var other = await SeedAsync(10);
        var version = (await world.HeldAsync(device.DeviceId, second)).StateVersion;
        var stored = await world.RowAsync(second);
        await using var services = world.InvalidatingServices();
        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync();
            var from = await database.LogicalDevices.Include(found => found.Sources)
                .SingleAsync(found => found.Id == device.DeviceId);
            var to = await database.LogicalDevices.Include(found => found.Sources)
                .SingleAsync(found => found.Id == other.DeviceId);
            var moved = from.DetachSource(second, DeviceRows.Start.AddMinutes(2));
            to.AttachSource(moved, DeviceRows.Start.AddMinutes(2));
            await database.SaveChangesAsync();
            await transaction.RollbackAsync();
        }

        (await world.HeldAsync(device.DeviceId, second)).StateVersion.Should().Be(version);
        (await world.RowAsync(second)).Should().Be(stored);
    }

    [Fact]
    public async Task A_health_descriptor_or_label_change_keeps_the_unwritten_state()
    {
        var device = await SeedAsync(10);
        var version = await world.ReportAsync(device, TestLamps.Light(brightness: 30));
        var stored = await world.RowAsync(device.SourceId);
        await using var services = world.InvalidatingServices();
        await using (var scope = services.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var aggregate = await database.LogicalDevices.Include(found => found.Sources)
                .SingleAsync(found => found.Id == device.DeviceId);
            aggregate.RecordSourceHealth(device.SourceId, SourceHealth.Offline, DeviceRows.Start.AddMinutes(2));
            aggregate.Rename("Renamed lamp", DeviceRows.Start.AddMinutes(3));
            database.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device.DeviceId, "switch", 1, "Left"));
            var current = await database.DeviceCurrentStates.SingleAsync(state => state.DeviceSourceId == device.SourceId);
            current.UpdateCapabilityDescriptor(null, DeviceRows.Start.AddMinutes(4));
            await database.SaveChangesAsync();
        }

        var held = await world.HeldAsync(device.DeviceId, device.SourceId);

        held.StateVersion.Should().Be(version);
        BrightnessOf(held).Should().Be(30);
        (await world.RowAsync(device.SourceId))!.Version.Should().Be(stored!.Version);
    }

    [Fact]
    public async Task A_source_moved_to_an_active_device_is_answered_with_its_stored_state_before_it_reports()
    {
        var target = await SeedAsync(10);
        var moved = await SeedAsync(45);
        await world.ReportAsync(target, TestLamps.Light(brightness: 30));

        await ChangeAsync(service => service.MergeAsync(target.DeviceId, moved.DeviceId));

        BrightnessOf(await world.HeldAsync(target.DeviceId, moved.SourceId)).Should().Be(45);
    }

    private static int BrightnessOf(HeldSourceState state)
    {
        using var typed = JsonDocument.Parse(state.TypedStateJson!);
        return typed.RootElement.GetProperty("brightness").GetInt32();
    }

    private async Task<HeldSourceState[]> HeldSourcesAsync(Guid deviceId, Guid sourceId) =>
        (await world.Grain(deviceId).ReadAsync([sourceId])).Sources.Where(source => source.SourceId == sourceId).ToArray();

    private Task<SeededDevice> SeedAsync(int brightness) =>
        world.SeedAsync(TestLamps.Light(brightness: brightness), TestLamps.Descriptor());

    private async Task<(SeededDevice Device, Guid Second)> SeedWithTwoSourcesAsync()
    {
        var device = await SeedAsync(10);
        var second = await DeviceRows.AddSourceAsync(
            world.ConnectionString, device.DeviceId,
            new StoredState(LiveDeviceWorld.Json(TestLamps.Light(brightness: 20))));
        await world.ReportAsync(device with { SourceId = second }, TestLamps.Light(brightness: 30));
        return (device, second);
    }

    private async Task ChangeAsync(Func<LogicalDeviceService, Task> change)
    {
        await using var services = world.InvalidatingServices();
        await using var scope = services.CreateAsyncScope();
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.UserId.Returns(Guid.NewGuid());
        accessor.Principal.Returns((ClaimsPrincipal?)null);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.GetEffectiveDeviceAccessAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => new EffectiveDeviceAccessResponse(call.ArgAt<Guid>(1), true, true, "test", null));
        authorization.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(["devices.view", "devices.control", "devices.manage"]));
        await change(new LogicalDeviceService(
            scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            world.Clock,
            new NoOpLogicalDeviceRealtimeNotifier(),
            NullLogger<LogicalDeviceService>.Instance,
            accessor,
            authorization,
            Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            Substitute.For<Reeve.Application.Devices.ISourceRemovalNotifier>(),
            new NoWorkflowDraftRewrites(),
            world.States, new RecordingSourceSwitches(), new RecordingDefinitionAnnouncer(), PluginViews.Over(scope.ServiceProvider.GetRequiredService<ReeveDbContext>()), global::NSubstitute.Substitute.For<global::Reeve.Application.Devices.IDeviceViewerSnapshotProvider>()));
    }
}
