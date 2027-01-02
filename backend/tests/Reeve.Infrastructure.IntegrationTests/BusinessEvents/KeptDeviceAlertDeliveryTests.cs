using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class KeptDeviceAlertDeliveryTests : IAsyncLifetime
{
    private DeviceRemovedWorld world = null!;

    public async ValueTask InitializeAsync() => world = await DeviceRemovedWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task A_removal_by_the_plugin_of_a_device_a_meter_reads_raises_the_alert_once()
    {
        var kept = await AddMeteredAsync();

        await RemoveByPluginAsync(kept);
        var raised = await AlertAsync(kept.Id);
        await RaiseAgainAsync(new KeptDeviceChanged(kept.Id));

        raised.Should().NotBeNull();
        raised!.Active.Should().BeTrue();
        raised.Payload.Message.Should().Contain("'Lamp'").And.Contain("'Main meter'");
        var again = await AlertAsync(kept.Id);
        again!.Active.Should().BeTrue();
        again.Occurrence.Should().Be(raised.Occurrence);
        (await SourceAsync(kept.Id)).Health.Should().Be(SourceHealth.Offline);
    }

    [Fact]
    public async Task A_source_already_reported_offline_still_raises_the_alert_when_it_is_removed()
    {
        var kept = await AddMeteredAsync();
        await using var sink = world.Sink(InstanceOf(kept));
        await sink.DeviceAvailabilityChangedAsync(ExternalIdOf(kept), false, CancellationToken.None);

        await sink.DeviceRemovedAsync(ExternalIdOf(kept), CancellationToken.None);
        await world.AllDeliveredAsync();

        (await AlertAsync(kept.Id))!.Active.Should().BeTrue();
    }

    [Fact]
    public async Task The_alert_clears_when_the_source_comes_back()
    {
        var kept = await AddMeteredAsync();
        await RemoveByPluginAsync(kept);
        await RememberOpenAlertAsync(kept.Id);

        await using (var sink = world.Sink(InstanceOf(kept)))
        {
            await sink.DeviceAvailabilityChangedAsync(ExternalIdOf(kept), true, CancellationToken.None);
        }

        await world.AllDeliveredAsync();
        await RaiseAgainAsync(new KeptDeviceChanged(kept.Id));

        (await AlertAsync(kept.Id))!.Active.Should().BeFalse();
    }

    [Fact]
    public async Task The_alert_clears_when_the_device_is_removed()
    {
        var kept = await AddMeteredAsync();
        await RemoveByPluginAsync(kept);
        await using (var db = world.Open())
        {
            await db.UtilityMeters.ExecuteDeleteAsync();
        }

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(kept.Id);
        }

        await world.AllDeliveredAsync();
        await RaiseAgainAsync(new DeviceRemoved([new RemovedDevice(kept.Id, "Lamp")]));

        (await AlertAsync(kept.Id))!.Active.Should().BeFalse();
    }

    [Fact]
    public async Task The_alert_clears_when_a_working_device_is_merged_into_the_kept_one()
    {
        var kept = await AddMeteredAsync();
        var replacement = await world.AddDeviceAsync();
        await RemoveByPluginAsync(kept);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).MergeAsync(kept.Id, replacement.Id);
        }

        await world.AllDeliveredAsync();

        (await AlertAsync(kept.Id))!.Active.Should().BeFalse();
    }

    [Fact]
    public async Task An_alert_write_that_fails_is_delivered_again()
    {
        var kept = await AddMeteredAsync();
        world.Faults.FailOnce();

        await RemoveByPluginAsync(kept);

        world.Faults.Failed.Should().Be(1);
        (await AlertAsync(kept.Id))!.Active.Should().BeTrue();
    }

    [Fact]
    public async Task An_outage_of_the_plugin_instance_leaves_the_removed_source_alone()
    {
        var kept = await AddMeteredAsync();
        await RemoveByPluginAsync(kept);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            var outage = new PluginInstanceOutage(scope.ServiceProvider.GetRequiredService<ReeveDbContext>(),
                Substitute.For<IDeviceModelGate>(), scope.ServiceProvider.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>(),
                Substitute.For<IDeviceRealtimeNotifier>(), new RecordingSourceSwitches(), NullLogger<PluginInstanceOutage>.Instance);
            await outage.RecordAsync(InstanceOf(kept), CancellationToken.None);
            await outage.LiftAsync(InstanceOf(kept), CancellationToken.None);
        }

        var source = await SourceAsync(kept.Id);
        source.Health.Should().Be(SourceHealth.Offline);
        source.OfflineByHost.Should().BeFalse();
    }

    private static Guid InstanceOf(LogicalDevice device) => device.Sources.Single().PluginInstanceId;

    private static string ExternalIdOf(LogicalDevice device) => device.Sources.Single().ExternalId;

    private async Task<LogicalDevice> AddMeteredAsync()
    {
        var device = await world.AddDeviceAsync();
        await using var db = world.Open();
        db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Main meter", UtilityType.Electricity, device.Id,
            "energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, DeviceRemovedWorld.Now));
        await db.SaveChangesAsync();
        return device;
    }

    private async Task RemoveByPluginAsync(LogicalDevice device)
    {
        await using (var sink = world.Sink(InstanceOf(device)))
        {
            await sink.DeviceRemovedAsync(ExternalIdOf(device), CancellationToken.None);
        }

        await world.AllDeliveredAsync();
    }

    private async Task RaiseAgainAsync<TEvent>(TEvent happened)
        where TEvent : class
    {
        await using (var scope = world.Main.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            scope.ServiceProvider.GetRequiredService<IBusinessEvents>().Raise(db, happened);
            await db.SaveChangesAsync();
        }

        await world.AllDeliveredAsync();
    }

    private async Task RememberOpenAlertAsync(Guid deviceId)
    {
        var alerts = await world.Main.GetRequiredService<IOpenAlertReader>().ListOpenAsync([DeviceKeptForMetersAlerts.Code]);
        alerts.Should().ContainSingle().Which.Parameters["deviceId"].Should().Be(deviceId.ToString("D"));
        world.OpenAlerts.Set(AlertStates.Open(alerts));
    }

    private async Task<AlertRecord?> AlertAsync(Guid deviceId)
    {
        var hash = DeviceKeptForMetersAlerts.FingerprintOf(deviceId).Hash;
        await using var db = world.Open();
        return (await db.AlertRows.AsNoTracking().SingleOrDefaultAsync(row => row.Fingerprint == hash))?.ToRecord();
    }

    private async Task<DeviceSource> SourceAsync(Guid deviceId)
    {
        await using var db = world.Open();
        return await db.DeviceSources.AsNoTracking().SingleAsync(source => EF.Property<Guid>(source, "LogicalDeviceId") == deviceId);
    }
}
