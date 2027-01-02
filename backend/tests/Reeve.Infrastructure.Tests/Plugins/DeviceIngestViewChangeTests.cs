using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Api.Contracts.Changes;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceIngestViewChangeTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeClusterBus _bus = new();
    private readonly FakeLiveDeviceStates _liveStates = new();
    private readonly Dictionary<Guid, DeviceIngestView> _rows = new();
    private readonly List<Guid> _reads = [];
    private readonly DeviceIngestViewCache _cache;
    private readonly ChangeInterceptor _interceptor;
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
        .Options);

    public DeviceIngestViewChangeTests()
    {
        _cache = new DeviceIngestViewCache(
            (id, _) =>
            {
                _reads.Add(id);
                return Task.FromResult(_rows.GetValueOrDefault(id));
            },
            new TestClock(Now),
            new FakeDeviceView());
        var channel = ChannelOver(_cache, _bus);
        _interceptor = new ChangeInterceptor(() => channel, NullLogger<ChangeInterceptor>.Instance);
    }

    [Fact]
    public async Task A_source_health_flip_forces_one_reread()
    {
        var (device, source) = await TrackCachedAsync();

        device.RecordSourceHealth(source.Id, SourceHealth.Offline, Now.AddMinutes(1));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_source_the_host_takes_offline_forces_one_reread()
    {
        var (device, source) = await TrackCachedAsync();

        _db.Entry(source).Property(item => item.OfflineByHost).CurrentValue = true;
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_freshness_override_forces_one_reread()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_critical_capability_edit_forces_one_reread()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetCriticalCapabilityKeys(["power"]);
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_failover_policy_edit_forces_one_reread()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFailoverPolicy(FailoverPolicy.Sticky, Now.AddMinutes(1));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_new_channel_label_forces_one_reread()
    {
        var (device, _) = await TrackCachedAsync();

        _db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device.Id, "switch", 1, "Left"));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Theory]
    [InlineData("added")]
    [InlineData("renamed")]
    [InlineData("removed")]
    public async Task A_tracked_capability_row_forces_one_reread_and_tells_peers(string change)
    {
        var (device, _) = await TrackCachedAsync();
        var capability = new DeviceCapability(Guid.NewGuid(), device.Id, "power", "Power", true, null);
        if (change != "added")
        {
            _db.Attach(capability);
        }

        switch (change)
        {
            case "added":
                _db.DeviceCapabilities.Add(capability);
                break;
            case "renamed":
                capability.SetFriendlyName("Kettle");
                break;
            default:
                _db.DeviceCapabilities.Remove(capability);
                break;
        }

        await SaveAsync();

        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<ChangeMessage>()
            .Which.Changes.Should().ContainSingle(change => change.Kind == nameof(ChangeKind.Device))
            .Which.Ids.Should().Equal(device.Id);
        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_new_capability_descriptor_forces_one_reread()
    {
        var (device, source) = await TrackCachedAsync();

        _db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"capabilities":[]}""")));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_replaced_capability_descriptor_forces_one_reread()
    {
        var (device, source) = await TrackCachedAsync();
        var state = new DeviceCurrentState(
            source.Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"capabilities":[]}"""));
        _db.Attach(state);

        state.UpdateCapabilityDescriptor(JsonDocument.Parse("""{"capabilities":[{"key":"power"}]}"""), Now.AddMinutes(1));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_source_moved_between_devices_forces_one_reread_of_each()
    {
        var (first, moved) = await TrackCachedAsync();
        var (second, _) = await TrackCachedAsync();

        first.AttachSource(new DeviceSource(Guid.NewGuid(), "spare", "Light", null, Now), Now.AddMinutes(1));
        first.DetachSource(moved.Id, Now.AddMinutes(2));
        second.AttachSource(moved, Now.AddMinutes(2));
        await SaveAsync();

        await AssertRereadOnceAsync(first.Id);
        await AssertRereadOnceAsync(second.Id);
    }

    [Fact]
    public async Task A_removed_device_is_not_served_after_the_save()
    {
        var (device, _) = await TrackCachedAsync();

        _db.LogicalDevices.Remove(device);
        _rows.Remove(device.Id);
        await SaveAsync();

        (await _cache.GetAsync(device.Id, default)).Should().BeNull();
        _cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_save_of_runtime_columns_keeps_the_view_and_tells_nobody()
    {
        var (device, source) = await TrackCachedAsync();
        var state = new DeviceCurrentState(source.Id, null, Now, Now);
        _db.Attach(state);

        state.Update(JsonDocument.Parse("""{"on":true}"""), Now.AddMinutes(4), Now.AddMinutes(4));
        await SaveAsync();
        await _cache.GetAsync(device.Id, default);

        _reads.Should().BeEmpty();
        _bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_replica_drops_the_views_of_the_devices_one_save_changed()
    {
        var (first, firstSource) = await TrackCachedAsync();
        var (second, secondSource) = await TrackCachedAsync();
        var read = new List<Guid>();
        using var elsewhere = new DeviceIngestViewCache(
            (id, _) =>
            {
                read.Add(id);
                return Task.FromResult(_rows.GetValueOrDefault(id));
            },
            new TestClock(Now),
            new FakeDeviceView());
        await elsewhere.GetAsync(first.Id, default);
        await elsewhere.GetAsync(second.Id, default);
        read.Clear();

        first.RecordSourceHealth(firstSource.Id, SourceHealth.Offline, Now.AddMinutes(1));
        second.RecordSourceHealth(secondSource.Id, SourceHealth.Offline, Now.AddMinutes(1));
        await SaveAsync();
        var message = (ChangeMessage)_bus.Published.Should().ContainSingle().Which.Payload!;
        await ChannelOver(elsewhere, new FakeClusterBus()).ReceiveAsync(message, CancellationToken.None);
        await elsewhere.GetAsync(first.Id, default);
        await elsewhere.GetAsync(second.Id, default);

        read.Should().Equal(first.Id, second.Id);
    }

    [Fact]
    public async Task A_structural_change_evicts_the_view()
    {
        var (device, source) = await TrackCachedAsync();
        var (moved, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        device.SetCriticalCapabilityKeys(["power"]);
        device.SetFailoverPolicy(FailoverPolicy.Sticky, Now.AddMinutes(1));
        _db.Entry(device).Property(d => d.DeviceType).CurrentValue = "Switch";
        _db.Entry(source).Property(s => s.Priority).CurrentValue = 3;
        _db.Entry(source).Property(s => s.ExternalId).CurrentValue = "renamed-feed";
        AttachNew(moved, "spare", Now.AddMinutes(2));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
        await AssertRereadOnceAsync(moved.Id);
    }

    [Fact]
    public async Task A_backup_source_moved_between_devices_evicts_both()
    {
        var (first, _) = await TrackCachedAsync();
        var (second, _) = await TrackCachedAsync();
        var backup = AttachNew(first, "backup", Now.AddMinutes(1));
        _db.ChangeTracker.DetectChanges();
        _db.ChangeTracker.AcceptAllChanges();

        first.DetachSource(backup.Id, Now.AddMinutes(2));
        second.AttachSource(backup, Now.AddMinutes(2));
        await SaveAsync();

        await AssertRereadOnceAsync(first.Id);
        await AssertRereadOnceAsync(second.Id);
    }

    [Fact]
    public async Task A_failed_save_still_drops_the_view_it_may_have_changed()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        var evicted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cache.Invalidated += _ => evicted.TrySetResult();
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SaveChangesFailedAsync(ErrorData());
        await evicted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_descriptor_push_for_an_untracked_source_still_drops_the_device_that_holds_it()
    {
        var (device, source) = await TrackCachedAsync();
        _db.Entry(source).State = EntityState.Detached;
        _db.Entry(device).State = EntityState.Detached;

        _db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"capabilities":[]}""")));
        await SaveAsync();

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_deleted_device_is_reset_after_the_save()
    {
        var (device, _) = await TrackCachedAsync();

        _db.LogicalDevices.Remove(device);
        await SaveAsync();

        _liveStates.Resets.Should().ContainSingle().Which.Should().Equal(device.Id);
    }

    [Fact]
    public async Task A_deleted_source_resets_the_device_that_held_it()
    {
        var (device, source) = await TrackCachedAsync();

        _db.Remove(source);
        await SaveAsync();

        _liveStates.Resets.Should().ContainSingle().Which.Should().Equal(device.Id);
    }

    [Fact]
    public async Task A_moved_source_resets_only_the_device_it_left()
    {
        var (first, moved) = await TrackCachedAsync();
        var (second, _) = await TrackCachedAsync();

        AttachNew(first, "spare", Now.AddMinutes(1));
        first.DetachSource(moved.Id, Now.AddMinutes(2));
        second.AttachSource(moved, Now.AddMinutes(2));
        await SaveAsync();

        _liveStates.Resets.Should().ContainSingle().Which.Should().Equal(first.Id);
    }

    [Fact]
    public async Task A_device_removal_resets_the_removed_device()
    {
        var (device, _) = await TrackCachedAsync();

        await LogicalDeviceRemoval.RemoveAsync(_db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), device, default);
        await SaveAsync();

        _liveStates.Resets.Should().ContainSingle().Which.Should().Equal(device.Id);
    }

    [Fact]
    public async Task A_health_descriptor_label_or_added_source_change_resets_nothing()
    {
        var (device, source) = await TrackCachedAsync();

        device.RecordSourceHealth(source.Id, SourceHealth.Offline, Now.AddMinutes(1));
        device.RenameSource(source.Id, "ceiling", Now.AddMinutes(2));
        AttachNew(device, "spare", Now.AddMinutes(3));
        _db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), device.Id, "switch", 1, "Left"));
        _db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"capabilities":[]}""")));
        await SaveAsync();

        _liveStates.Resets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reset_that_fails_does_not_fail_the_save()
    {
        var (device, _) = await TrackCachedAsync();
        _liveStates.Failure = new InvalidOperationException("no silo");

        _db.LogicalDevices.Remove(device);
        var save = SaveAsync;

        await save.Should().NotThrowAsync();
        await AssertRereadOnceAsync(device.Id);
    }

    private async Task<(LogicalDevice Device, DeviceSource Source)> TrackCachedAsync()
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-" + Guid.NewGuid().ToString("N")[..8], "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "lamp", null, source, Now);
        _db.Attach(device);
        _rows[device.Id] = DeviceIngestViewCacheTests.ViewOf(device.Id, source.Id);
        await _cache.GetAsync(device.Id, default);
        _reads.Remove(device.Id);
        return (device, source);
    }

    private DeviceSource AttachNew(LogicalDevice device, string externalId, DateTimeOffset at)
    {
        var added = new DeviceSource(Guid.NewGuid(), externalId, "Light", null, Now);
        device.AttachSource(added, at);
        _db.Entry(added).State = EntityState.Added;
        return added;
    }

    private async Task AssertRereadOnceAsync(Guid id)
    {
        await _cache.GetAsync(id, default);
        await _cache.GetAsync(id, default);

        _reads.Count(read => read == id).Should().Be(1);
        _reads.RemoveAll(read => read == id);
    }

    private async Task SaveAsync()
    {
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SavedChangesAsync(new SaveChangesCompletedEventData(null!, (_, _) => "", _db, 1), 1);
    }

    private DbContextEventData ContextData() => new(null!, (_, _) => "", _db);

    private DbContextErrorEventData ErrorData() =>
        new(null!, (_, _) => "", _db, new DbUpdateException("save failed"));

    private ChangeChannel ChannelOver(DeviceIngestViewCache cache, FakeClusterBus bus) => new(
        [], [new DeviceIngestViewFollower(() => cache)], [new DeviceGrainResetFollower(() => _liveStates)], [], bus, TimeProvider.System,
        NullLogger<ChangeChannel>.Instance);

    public void Dispose()
    {
        _db.Dispose();
        _cache.Dispose();
    }
}
