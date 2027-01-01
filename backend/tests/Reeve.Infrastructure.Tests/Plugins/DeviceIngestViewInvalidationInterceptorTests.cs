using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;
using Reeve.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceIngestViewInvalidationInterceptorTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 10, 0, 0, TimeSpan.Zero);

    private readonly FakeClusterBus _bus = new();
    private readonly DeviceIngestViewPending _pending = new();
    private readonly FakeLiveDeviceStates _liveStates = new();
    private readonly Dictionary<Guid, DeviceIngestView> _rows = new();
    private readonly List<Guid> _reads = [];
    private readonly DeviceIngestViewCache _cache;
    private readonly DeviceIngestViewInvalidationInterceptor _interceptor;
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
        .Options);

    public DeviceIngestViewInvalidationInterceptorTests()
    {
        _cache = new DeviceIngestViewCache(
            (id, _) =>
            {
                _reads.Add(id);
                return Task.FromResult(_rows.GetValueOrDefault(id));
            },
            new TestClock(Now),
            _bus,
            _pending,
new FakeDeviceView());
        _interceptor = new DeviceIngestViewInvalidationInterceptor(_pending, () => _cache, () => _liveStates, NullLogger<DeviceIngestViewInvalidationInterceptor>.Instance);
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
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().Equal(device.Id);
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
    public async Task A_save_that_changes_nothing_the_view_carries_keeps_it()
    {
        var (device, source) = await TrackCachedAsync();
        var state = new DeviceCurrentState(source.Id, null, Now, Now);
        _db.Attach(state);

        device.Rename("lamp two", Now.AddMinutes(1));
        device.RenameSource(source.Id, "ceiling", Now.AddMinutes(2));
        device.AssignRoom(Guid.NewGuid(), Now.AddMinutes(3));
        state.Update(JsonDocument.Parse("""{"on":true}"""), Now.AddMinutes(4), Now.AddMinutes(4));
        await SaveAsync();
        await _cache.GetAsync(device.Id, default);

        _reads.Should().BeEmpty();
        _bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task One_save_announces_every_changed_device_to_peers_in_one_hint()
    {
        var (first, firstSource) = await TrackCachedAsync();
        var (second, secondSource) = await TrackCachedAsync();
        await TrackCachedAsync();

        first.RecordSourceHealth(firstSource.Id, SourceHealth.Offline, Now.AddMinutes(1));
        second.RecordSourceHealth(secondSource.Id, SourceHealth.Offline, Now.AddMinutes(1));
        await SaveAsync();

        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().BeEquivalentTo(new[] { first.Id, second.Id });
    }

    [Fact]
    public async Task A_structural_change_evicts_the_view_here_and_publishes_nothing()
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
        _bus.Published.Should().BeEmpty("peers see a structure change through the device pass");
    }

    [Fact]
    public async Task A_backup_source_moved_between_devices_evicts_both_here_and_publishes_nothing()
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
        _bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task An_active_source_moved_between_devices_evicts_both_here_and_publishes_the_device_that_switched()
    {
        var (first, moved) = await TrackCachedAsync();
        var (second, _) = await TrackCachedAsync();

        AttachNew(first, "spare", Now.AddMinutes(1));
        first.DetachSource(moved.Id, Now.AddMinutes(2));
        second.AttachSource(moved, Now.AddMinutes(2));
        await SaveAsync();

        await AssertRereadOnceAsync(first.Id);
        await AssertRereadOnceAsync(second.Id);
        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().Equal(first.Id);
    }

    [Fact]
    public async Task A_health_or_last_active_change_publishes_the_device()
    {
        var (health, healthSource) = await TrackCachedAsync();
        var (active, _) = await TrackCachedAsync();

        health.RecordSourceHealth(healthSource.Id, SourceHealth.Offline, Now.AddMinutes(1));
        _db.Entry(active).Property(d => d.LastActiveSourceId).CurrentValue = Guid.NewGuid();
        await SaveAsync();

        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().BeEquivalentTo(new[] { health.Id, active.Id });
        await AssertRereadOnceAsync(health.Id);
        await AssertRereadOnceAsync(active.Id);
    }

    [Fact]
    public async Task A_channel_label_or_descriptor_change_still_publishes()
    {
        var (labelled, _) = await TrackCachedAsync();
        var (described, source) = await TrackCachedAsync();

        _db.DeviceChannelLabels.Add(new DeviceChannelLabel(Guid.NewGuid(), labelled.Id, "switch", 1, "Left"));
        _db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"capabilities":[]}""")));
        await SaveAsync();

        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().BeEquivalentTo(new[] { labelled.Id, described.Id });
    }

    [Fact]
    public async Task A_save_with_both_kinds_publishes_the_device()
    {
        var (device, source) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        device.RecordSourceHealth(source.Id, SourceHealth.Offline, Now.AddMinutes(1));
        await SaveAsync();

        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().Equal(device.Id);
        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_source_row_changed_in_both_kinds_publishes_its_device()
    {
        var (device, source) = await TrackCachedAsync();

        device.RecordSourceHealth(source.Id, SourceHealth.Offline, Now.AddMinutes(1));
        _db.Entry(source).Property(s => s.Priority).CurrentValue = 4;
        await SaveAsync();

        _bus.Published.Should().ContainSingle()
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().Equal(device.Id);
    }

    [Fact]
    public async Task A_failed_save_still_drops_the_view_it_may_have_changed()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SaveChangesFailedAsync(ErrorData());

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_change_saved_inside_a_transaction_drops_the_view_only_when_it_ends()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        _db.ChangeTracker.AcceptAllChanges();
        await _cache.GetAsync(device.Id, default);
        _reads.Should().BeEmpty();

        await _interceptor.TransactionCommittedAsync(null!, TransactionEndData());

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_transaction_that_fails_to_commit_still_drops_the_view_because_its_outcome_is_unknown()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.TransactionFailedAsync(
            null!,
            new TransactionErrorEventData(null!, (_, _) => "", null!, _db, Guid.NewGuid(), Guid.NewGuid(), true, "Commit", new InvalidOperationException("connection lost"), Now, TimeSpan.Zero));

        await AssertRereadOnceAsync(device.Id);
    }

    [Fact]
    public async Task A_descriptor_push_names_its_device_when_the_source_is_tracked_so_peers_do_not_scan()
    {
        var (device, source) = await TrackCachedAsync();

        _db.DeviceCurrentStates.Add(new DeviceCurrentState(
            source.Id, null, Now, Now, capabilityDescriptorJson: JsonDocument.Parse("""{"capabilities":[]}""")));
        await SaveAsync();

        var hint = _bus.Published.Should().ContainSingle().Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>().Subject;
        hint.LogicalDeviceIds.Should().Equal(device.Id);
        hint.SourceIds.Should().BeEmpty();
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
    public async Task A_rolled_back_transaction_still_drops_the_view_because_its_outcome_is_unknown()
    {
        var (device, _) = await TrackCachedAsync();

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.TransactionRolledBackAsync(null!, TransactionEndData());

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

        await LogicalDeviceRemoval.RemoveAsync(_db, device, default);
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
    public async Task A_reset_inside_a_transaction_waits_for_the_commit_and_names_every_device_at_once()
    {
        var (first, _) = await TrackCachedAsync();
        var (second, _) = await TrackCachedAsync();

        _db.LogicalDevices.Remove(first);
        await _interceptor.SavingChangesAsync(ContextData(), default);
        _db.ChangeTracker.AcceptAllChanges();
        _db.LogicalDevices.Remove(second);
        await _interceptor.SavingChangesAsync(ContextData(), default);
        _liveStates.Resets.Should().BeEmpty();

        await _interceptor.TransactionCommittedAsync(null!, TransactionEndData());

        _liveStates.Resets.Should().ContainSingle().Which.Should().BeEquivalentTo(new[] { first.Id, second.Id });
    }

    [Fact]
    public async Task A_rolled_back_or_failed_change_resets_nothing()
    {
        var (first, _) = await TrackCachedAsync();
        var (second, _) = await TrackCachedAsync();

        _db.LogicalDevices.Remove(first);
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.TransactionRolledBackAsync(null!, TransactionEndData());
        _db.ChangeTracker.AcceptAllChanges();
        _db.LogicalDevices.Remove(second);
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SaveChangesFailedAsync(ErrorData());
        await _interceptor.TransactionCommittedAsync(null!, TransactionEndData());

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

    private TransactionEndEventData TransactionEndData() =>
        new(null!, (_, _) => "", null!, _db, Guid.NewGuid(), Guid.NewGuid(), true, Now, TimeSpan.Zero);

    public void Dispose()
    {
        _db.Dispose();
        _cache.Dispose();
    }
}
