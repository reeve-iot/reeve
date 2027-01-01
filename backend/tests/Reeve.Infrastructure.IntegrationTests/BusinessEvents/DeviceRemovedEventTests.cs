using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.IntegrationTests.Devices;
using Reeve.Infrastructure.Locations;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BusinessEvents;

[Collection("InfrastructureIntegration")]
public sealed class DeviceRemovedEventTests : IAsyncLifetime
{
    private DeviceRemovedWorld world = null!;

    public async ValueTask InitializeAsync() => world = await DeviceRemovedWorld.StartAsync();

    public async ValueTask DisposeAsync() => await world.DisposeAsync();

    [Fact]
    public async Task Deleting_a_device_clears_its_alert_and_leaves_the_alert_of_another()
    {
        var device = await world.AddDeviceAsync();
        var other = await world.AddDeviceAsync();
        await world.RaiseAlertAsync(device.Id);
        await world.RaiseAlertAsync(other.Id);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(device.Id);
        }

        await ClearedAsync(device.Id);
        (await world.AlertOpenAsync(other.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_the_last_source_clears_the_alert_of_the_device()
    {
        var device = await world.AddDeviceAsync();
        await world.RaiseAlertAsync(device.Id);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveSourceAsync(device.Sources.Single().Id);
        }

        await ClearedAsync(device.Id);
    }

    [Fact]
    public async Task Removing_one_of_two_sources_says_nothing_was_removed()
    {
        var device = await world.AddDeviceAsync(Guid.NewGuid(), Guid.NewGuid());
        var other = await world.AddDeviceAsync();

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveSourceAsync(device.Sources.First().Id);
        }

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(other.Id);
        }

        (await world.RemovedAsync()).Should().Equal(other.Id);
    }

    [Fact]
    public async Task Merging_a_device_away_clears_its_alert_and_keeps_the_one_of_the_target()
    {
        var target = await world.AddDeviceAsync();
        var merged = await world.AddDeviceAsync();
        await world.RaiseAlertAsync(target.Id);
        await world.RaiseAlertAsync(merged.Id);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).MergeAsync(target.Id, merged.Id);
        }

        await ClearedAsync(merged.Id);
        (await world.AlertOpenAsync(target.Id)).Should().BeTrue();
    }

    [Fact]
    public async Task Purging_a_retired_device_clears_its_alert()
    {
        var retired = await AddRetiredDeviceAsync();
        await world.RaiseAlertAsync(retired);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var signal = Substitute.For<IDeviceModelJobSignal>();
            var purger = new RetiredDevicePurger(db,
                GateTestKit.Gate(db, new EfDeviceModelJobStore(db, signal, TimeProvider.System), signal), [],
                Substitute.For<ILogicalDeviceRealtimeNotifier>(), scope.ServiceProvider.GetRequiredService<IBusinessEvents>(),
                Substitute.For<IDeviceViewerSnapshotProvider>(), NullLogger<RetiredDevicePurger>.Instance);
            (await purger.PurgeAsync(TimeSpan.FromDays(30), DeviceRemovedWorld.Now, CancellationToken.None)).Should().Be(1);
        }

        await ClearedAsync(retired);
    }

    [Fact]
    public async Task Removing_a_users_presence_devices_says_it_once_for_all_of_them()
    {
        var (userId, first, second) = await AddPresenceDevicesAsync();
        await world.RaiseAlertAsync(first);
        await world.RaiseAlertAsync(second);

        await RemovePresenceDevicesAsync(userId, commit: true);

        (await world.RemovedAsync()).Should().BeEquivalentTo([first, second]);
        await world.AllDeliveredAsync();
        (await world.AlertOpenAsync(first)).Should().BeFalse();
        (await world.AlertOpenAsync(second)).Should().BeFalse();
        world.HeardNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task A_rolled_back_removal_raises_nothing()
    {
        var (userId, first, second) = await AddPresenceDevicesAsync();
        await world.RaiseAlertAsync(first);

        await RemovePresenceDevicesAsync(userId, commit: false);

        (await world.WaitingEventsAsync()).Should().Be(0);
        (await world.AlertOpenAsync(first)).Should().BeTrue();

        await RemovePresenceDevicesAsync(userId, commit: true);

        (await world.RemovedAsync()).Should().BeEquivalentTo([first, second]);
        await ClearedAsync(first);
    }

    [Fact]
    public async Task A_device_a_plugin_reports_as_removed_has_its_alert_cleared()
    {
        var instanceId = Guid.NewGuid();
        await using var seed = world.Open();
        seed.SeedPluginInstance(instanceId);
        var sink = world.Sink(instanceId);
        var externalId = $"0x{Guid.NewGuid():N}";
        await sink.DeviceDiscoveredAsync(new DiscoveredLockDevice(externalId, "Lock", null,
            new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true,
                new[] { LockStateTokens.Locked, LockStateTokens.Unlocked, LockStateTokens.Jammed })), CancellationToken.None);
        var deviceId = await seed.LogicalDevices.Where(device => device.Sources.Any(source => source.ExternalId == externalId))
            .Select(device => device.Id).SingleAsync();
        await world.RaiseAlertAsync(deviceId);

        await sink.DeviceRemovedAsync(externalId, CancellationToken.None);

        await ClearedAsync(deviceId);
    }

    [Fact]
    public async Task Deleting_a_plugin_instance_says_it_once_for_all_its_devices()
    {
        var instanceId = Guid.NewGuid();
        var first = await world.AddDeviceAsync(instanceId);
        var second = await world.AddDeviceAsync(instanceId);
        var shared = await world.AddDeviceAsync(Guid.NewGuid(), instanceId);
        await world.RaiseAlertAsync(first.Id);
        await world.RaiseAlertAsync(second.Id);
        await world.RaiseAlertAsync(shared.Id);

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.Plugins(scope.ServiceProvider).DeleteInstanceAsync(Guid.NewGuid(), instanceId, CancellationToken.None);
        }

        (await world.RemovedAsync()).Should().BeEquivalentTo([first.Id, second.Id]);
        await world.AllDeliveredAsync();
        (await world.AlertOpenAsync(first.Id)).Should().BeFalse();
        (await world.AlertOpenAsync(second.Id)).Should().BeFalse();
        (await world.AlertOpenAsync(shared.Id)).Should().BeTrue();
        world.HeardNothingMore().Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_delivery_is_done_again_and_the_alert_is_gone_then()
    {
        var device = await world.AddDeviceAsync();
        await world.RaiseAlertAsync(device.Id);
        world.Faults.FailOnce();

        await using (var scope = world.Main.CreateAsyncScope())
        {
            await world.LogicalDevices(scope.ServiceProvider).RemoveAsync(device.Id);
        }

        await ClearedAsync(device.Id);
        world.Faults.Failed.Should().Be(1);
        await world.AllDeliveredAsync();
    }

    [Fact]
    public async Task A_sync_that_read_the_device_before_its_deletion_does_not_bring_the_alert_back()
    {
        var device = await world.AddDeviceAsync();
        await using (var seed = world.Open())
        {
            seed.DeviceModelFindings.Add(new DeviceModelFinding(Guid.NewGuid(), device.Id, "automation", Guid.NewGuid(),
                "trigger:one", "device.capability.missing", "Missing.", FindingSeverity.Error, null, DeviceRemovedWorld.Now));
            await seed.SaveChangesAsync();
        }

        var registry = new HeldRaises(world.Main.GetRequiredService<IAlertRegistry>());
        await using var syncing = world.Open();
        var sync = new DeviceModelAlerts(new EfDeviceModelFindingStore(syncing), registry, Substitute.For<IAuditWriter>(),
                new TestClock(DeviceRemovedWorld.Now), NullLogger<DeviceModelAlerts>.Instance)
            .SyncDevicesAsync([device.Id], CancellationToken.None);
        await registry.EnteredAsync();
        await using var scope = world.Main.CreateAsyncScope();
        var removal = world.LogicalDevices(scope.ServiceProvider).RemoveAsync(device.Id);
        await world.WaitsForALockOrEndedAsync(removal);

        removal.IsCompleted.Should().BeFalse();
        registry.Release();
        await sync;
        await removal;

        await world.Changes.NextAsync();
        await ClearedAsync(device.Id);
    }

    private async Task ClearedAsync(Guid deviceId)
    {
        await world.Changes.NextAsync();
        (await world.AlertOpenAsync(deviceId)).Should().BeFalse();
    }

    private async Task<Guid> AddRetiredDeviceAsync()
    {
        await using var db = world.Open();
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var retiredAt = DeviceRemovedWorld.Now.AddDays(-40);
        var source = new DeviceSource(pluginId, "s1", "Light", "test", retiredAt.AddDays(-1));
        var original = new LogicalDevice(Guid.NewGuid(), "Light", "Old", null, source, retiredAt.AddDays(-1));
        var rehomed = LogicalDevice.RehomeSource(original, source.Id, "Switch", null, Guid.NewGuid(), retiredAt);
        db.LogicalDevices.AddRange(rehomed.From, rehomed.Target);
        await db.SaveChangesAsync();
        return rehomed.From.Id;
    }

    private async Task<(Guid UserId, Guid First, Guid Second)> AddPresenceDevicesAsync()
    {
        var first = await world.AddDeviceAsync();
        var second = await world.AddDeviceAsync();
        var userId = Guid.NewGuid();
        await using var db = world.Open();
        db.SeedUser(userId);
        db.UserPresenceDevices.Add(new UserPresenceDevice(first.Id, userId, DeviceKind.Phone, "first"));
        db.UserPresenceDevices.Add(new UserPresenceDevice(second.Id, userId, DeviceKind.Phone, "second"));
        await db.SaveChangesAsync();
        return (userId, first.Id, second.Id);
    }

    private async Task RemovePresenceDevicesAsync(Guid userId, bool commit)
    {
        await using var scope = world.Main.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var removal = new UserPresenceDeviceRemoval(db, Substitute.For<IDeviceModelGate>(),
            Substitute.For<ILogicalDeviceRealtimeNotifier>(), scope.ServiceProvider.GetRequiredService<IBusinessEvents>(),
            Substitute.For<IDeviceViewerSnapshotProvider>());
        await using var transaction = await db.Database.BeginTransactionAsync();
        await removal.RemoveInTransactionAsync(userId, CancellationToken.None);
        await db.SaveChangesAsync();
        if (commit)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await transaction.RollbackAsync();
        }
    }

    private sealed class HeldRaises(IAlertRegistry inner) : IAlertRegistry
    {
        private static readonly TimeSpan HangBound = TimeSpan.FromSeconds(60);

        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task EnteredAsync() => entered.Task.WaitAsync(HangBound);

        public void Release() => released.SetResult();

        public async Task RaiseAsync(AlertRaiseRequest request, int countDelta = 1, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await released.Task;
            await inner.RaiseAsync(request, countDelta, cancellationToken);
        }

        public Task<bool> ClearAsync(string fingerprint, DateTimeOffset now, DateTimeOffset? unlessSeenAfter = null,
            CancellationToken cancellationToken = default) =>
            inner.ClearAsync(fingerprint, now, unlessSeenAfter, cancellationToken);

        public Task<bool> AcknowledgeAsync(string fingerprint, Guid userId, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            inner.AcknowledgeAsync(fingerprint, userId, now, cancellationToken);

        public Task<bool> SnoozeAsync(string fingerprint, TimeSpan duration, Guid? userId, string? note, DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            inner.SnoozeAsync(fingerprint, duration, userId, note, now, cancellationToken);

        public Task<bool> SilenceAsync(string fingerprint, Guid? userId, string? note, DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            inner.SilenceAsync(fingerprint, userId, note, now, cancellationToken);

        public Task<bool> RemoveSuppressionAsync(string fingerprint, AlertSuppressionMode mode, DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            inner.RemoveSuppressionAsync(fingerprint, mode, now, cancellationToken);
    }
}
