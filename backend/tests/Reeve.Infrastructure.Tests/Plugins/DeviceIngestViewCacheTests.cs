using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class DeviceIngestViewCacheTests : IDisposable
{
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 10, 2, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeClusterBus _bus = new();
    private readonly Dictionary<Guid, DeviceIngestView> _rows = new();
    private readonly List<Guid> _reads = [];
    private readonly FakeDeviceView _devices = new();
    private readonly DeviceIngestViewCache _cache;

    public DeviceIngestViewCacheTests()
    {
        _cache = new DeviceIngestViewCache(
            (id, _) =>
            {
                _reads.Add(id);
                return Task.FromResult(_rows.GetValueOrDefault(id));
            },
            _clock,
            _bus,
            new DeviceIngestViewPending(),
            _devices);
    }

    [Fact]
    public async Task Two_updates_for_one_device_read_the_view_once()
    {
        var id = Stored();

        var first = await _cache.GetAsync(id, default);
        var second = await _cache.GetAsync(id, default);

        second.Should().BeSameAs(first);
        _reads.Should().Equal(id);
    }

    [Fact]
    public async Task Concurrent_updates_for_a_warm_device_read_nothing()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(async () => await _cache.GetAsync(id, default))));

        _reads.Should().Equal(id);
    }

    [Fact]
    public async Task A_local_invalidation_forces_exactly_one_reread_and_tells_peers()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        _cache.Invalidate([id]);
        await _cache.GetAsync(id, default);
        await _cache.GetAsync(id, default);

        _reads.Should().Equal(id, id);
        _bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.DeviceIngestViewChanged)
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>()
            .Which.LogicalDeviceIds.Should().Equal(id);
    }

    [Fact]
    public async Task Invalidating_one_device_keeps_the_others_cached()
    {
        var changed = Stored();
        var untouched = Stored();
        await _cache.GetAsync(changed, default);
        await _cache.GetAsync(untouched, default);
        _reads.Clear();

        _cache.Invalidate([changed]);
        await _cache.GetAsync(changed, default);
        await _cache.GetAsync(untouched, default);

        _reads.Should().Equal(changed);
    }

    [Fact]
    public async Task Invalidating_a_source_drops_the_device_that_holds_it()
    {
        var sourceId = Guid.NewGuid();
        var holder = Stored(sourceId);
        var other = Stored();
        await _cache.GetAsync(holder, default);
        await _cache.GetAsync(other, default);
        _reads.Clear();

        _cache.Invalidate([], [sourceId]);
        await _cache.GetAsync(holder, default);
        await _cache.GetAsync(other, default);

        _reads.Should().Equal(holder);
    }

    [Fact]
    public void Unknown_sources_are_cached_bounded_by_a_ttl_and_cleared_on_adoption()
    {
        var instanceId = Guid.NewGuid();
        const string externalId = " source-1 ";
        var token = _cache.LookupToken;
        _cache.RememberUnknownSource(instanceId, externalId, token);

        _cache.IsUnknownSource(instanceId, "source-1").Should().BeTrue();
        _cache.InvalidateSourceLookup(instanceId, "source-1");
        _cache.IsUnknownSource(instanceId, externalId).Should().BeFalse();
        _cache.RememberUnknownSource(instanceId, externalId, token);
        _cache.IsUnknownSource(instanceId, externalId).Should().BeFalse(
            "an in-flight miss from before adoption must not restore a negative cache entry");

        _clock.UtcNow += TimeSpan.FromSeconds(16);
        _cache.RememberUnknownSource(instanceId, externalId, _cache.LookupToken);
        _clock.UtcNow += TimeSpan.FromSeconds(16);
        _cache.IsUnknownSource(instanceId, externalId).Should().BeFalse();
    }

    [Fact]
    public void Invalidating_a_source_lookup_publishes_nothing()
    {
        _cache.InvalidateSourceLookup(Guid.NewGuid(), "source-1");

        _bus.Published.Should().BeEmpty("peers learn an adopted source from the device configuration, not from a hint");
    }

    [Fact]
    public void A_source_that_was_not_found_answers_unknown_while_the_devices_do_not_change()
    {
        var instanceId = Guid.NewGuid();
        _cache.RememberUnknownSource(instanceId, "unadopted", _cache.LookupToken);

        _cache.IsUnknownSource(instanceId, "unadopted").Should().BeTrue();
    }

    [Fact]
    public void A_source_that_was_not_found_is_looked_up_again_once_the_devices_have_changed()
    {
        var instanceId = Guid.NewGuid();
        _cache.RememberUnknownSource(instanceId, "adopted-on-a-peer", _cache.LookupToken);

        Install();

        _cache.IsUnknownSource(instanceId, "adopted-on-a-peer").Should().BeFalse(
            "the change since the lookup may have brought the source in");
    }

    [Fact]
    public void A_lookup_that_began_before_a_change_of_the_devices_cannot_remember_an_entry_that_hides_the_source()
    {
        var instanceId = Guid.NewGuid();
        var token = _cache.LookupToken;

        Install();
        _cache.RememberUnknownSource(instanceId, "raced", token);

        _cache.IsUnknownSource(instanceId, "raced").Should().BeFalse();
    }

    [Fact]
    public void Unknown_source_cache_does_not_evict_live_entries_to_make_room()
    {
        var instanceId = Guid.NewGuid();
        for (var i = 0; i < 2_049; i++)
        {
            _cache.RememberUnknownSource(instanceId, $"source-{i}", _cache.LookupToken);
        }

        _cache.IsUnknownSource(instanceId, "source-0").Should().BeTrue();
        _cache.IsUnknownSource(instanceId, "source-2047").Should().BeTrue();
        _cache.IsUnknownSource(instanceId, "source-2048").Should().BeFalse();
    }

    [Fact]
    public async Task A_hint_from_a_peer_forces_exactly_one_reread_and_is_not_echoed()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        await _bus.DeliverAsync(
            ClusterChannels.DeviceIngestViewChanged,
            new DeviceIngestViewInvalidation([id], []));
        await _cache.GetAsync(id, default);
        await _cache.GetAsync(id, default);

        _reads.Should().Equal(id, id);
        _bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reconnect_drops_every_view_because_hints_may_have_been_missed()
    {
        var a = Stored();
        var b = Stored();
        await _cache.GetAsync(a, default);
        await _cache.GetAsync(b, default);
        _reads.Clear();

        await _bus.TriggerReconcileAsync(ClusterChannels.DeviceIngestViewChanged);
        await _cache.GetAsync(a, default);
        await _cache.GetAsync(b, default);

        _reads.Should().BeEquivalentTo(new[] { a, b });
        _bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.DeviceIngestViewChanged)
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>().Which.All.Should().BeTrue();
    }

    [Fact]
    public void Invalidate_all_clears_negative_source_lookups()
    {
        var instanceId = Guid.NewGuid();
        _cache.RememberUnknownSource(instanceId, "unadopted", _cache.LookupToken);

        _cache.InvalidateAll();

        _cache.IsUnknownSource(instanceId, "unadopted").Should().BeFalse();
    }

    [Fact]
    public async Task A_reconnect_clears_negative_source_lookups()
    {
        var instanceId = Guid.NewGuid();
        _cache.RememberUnknownSource(instanceId, "unadopted", _cache.LookupToken);

        await _bus.TriggerReconcileAsync(ClusterChannels.DeviceIngestViewChanged);

        _cache.IsUnknownSource(instanceId, "unadopted").Should().BeFalse();
    }

    [Fact]
    public async Task A_cached_view_is_rebuilt_once_its_device_has_changed()
    {
        var id = Stored();
        Install(Row(id));
        await _cache.GetAsync(id, default);

        Install(Changed(id));
        await _cache.GetAsync(id, default);
        await _cache.GetAsync(id, default);

        _reads.Should().Equal(id, id);
        _bus.Published.Should().BeEmpty("a change of the devices reaches every replica by itself");
    }

    [Fact]
    public async Task A_view_whose_device_did_not_change_is_served_from_cache()
    {
        var kept = Stored();
        var other = Stored();
        Install(Row(kept), Row(other));
        await _cache.GetAsync(kept, default);

        Install(Row(kept), Changed(other));
        await _cache.GetAsync(kept, default);

        _reads.Should().Equal(kept);
    }

    [Fact]
    public async Task A_view_loaded_while_its_device_changes_is_rebuilt_on_the_next_read()
    {
        var id = Guid.NewGuid();
        Install(Row(id));
        var gate = new TaskCompletionSource<DeviceIngestView?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var cache = new DeviceIngestViewCache(
            (_, _) => ++reads == 1 ? gate.Task : Task.FromResult<DeviceIngestView?>(ViewOf(id)),
            _clock, _bus, new DeviceIngestViewPending(), _devices);
        var inFlight = cache.GetAsync(id, default).AsTask();

        Install(Changed(id));
        gate.SetResult(ViewOf(id));
        await inFlight;
        await cache.GetAsync(id, default);
        await cache.GetAsync(id, default);

        reads.Should().Be(2, "the first load may have read the rows before the commit that changed the device");
    }

    [Fact]
    public async Task A_device_the_new_state_no_longer_has_is_read_again_and_answers_null()
    {
        var id = Stored();
        Install(Row(id));
        await _cache.GetAsync(id, default);

        _rows.Remove(id);
        Install();

        (await _cache.GetAsync(id, default)).Should().BeNull();
        _cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_empty_peer_hint_does_not_cancel_an_in_flight_view_load()
    {
        var id = Guid.NewGuid();
        var gate = new TaskCompletionSource<DeviceIngestView?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var cache = new DeviceIngestViewCache(
            (_, _) => { reads++; return gate.Task; }, _clock, _bus, new DeviceIngestViewPending(), new FakeDeviceView());
        var pending = cache.GetAsync(id, default).AsTask();

        await _bus.DeliverAsync(ClusterChannels.DeviceIngestViewChanged, new DeviceIngestViewInvalidation([], []));
        gate.SetResult(ViewOf(id));
        await pending;
        await cache.GetAsync(id, default);

        reads.Should().Be(1);
    }

    [Fact]
    public async Task A_clear_all_hint_from_a_peer_drops_every_view_without_an_echo()
    {
        var a = Stored();
        var b = Stored();
        await _cache.GetAsync(a, default);
        await _cache.GetAsync(b, default);
        _reads.Clear();

        await _bus.DeliverAsync(ClusterChannels.DeviceIngestViewChanged, new DeviceIngestViewInvalidation([], [], All: true));
        await _cache.GetAsync(a, default);
        await _cache.GetAsync(b, default);

        _reads.Should().BeEquivalentTo(new[] { a, b });
        _bus.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Invalidating_all_drops_every_view_here_and_tells_peers()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        _cache.InvalidateAll();
        await _cache.GetAsync(id, default);

        _reads.Should().Equal(id, id);
        _bus.Published.Should().ContainSingle(p => p.Channel == ClusterChannels.DeviceIngestViewChanged)
            .Which.Payload.Should().BeOfType<DeviceIngestViewInvalidation>().Which.All.Should().BeTrue();
    }

    [Fact]
    public async Task A_batch_loads_a_view_once_even_when_the_cache_declines_to_keep_it()
    {
        var id = Guid.NewGuid();
        var reads = 0;
        DeviceIngestViewCache? cache = null;
        cache = new DeviceIngestViewCache(
            (_, _) =>
            {
                reads++;
                cache!.Invalidate([Guid.NewGuid()]);
                return Task.FromResult<DeviceIngestView?>(ViewOf(id));
            },
            _clock,
            _bus,
            new DeviceIngestViewPending(),
            new FakeDeviceView());
        using var owned = cache;
        var batch = new DeviceIngestBatch(cache);

        await batch.GetAsync(id, default);
        await batch.GetAsync(id, default);
        await batch.GetAsync(id, default);

        reads.Should().Be(1);
        cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_evicted_view_is_read_again_by_the_batch()
    {
        var id = Stored();
        var batch = new DeviceIngestBatch(_cache);
        await batch.GetAsync(id, default);

        batch.Evict(id);
        await batch.GetAsync(id, default);

        _reads.Should().Equal(id, id);
    }

    [Fact]
    public async Task A_removed_device_is_not_served_once_its_view_is_invalidated()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        _rows.Remove(id);
        _cache.Invalidate([id]);

        (await _cache.GetAsync(id, default)).Should().BeNull();
        _cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task An_unknown_device_is_read_every_time_and_never_held()
    {
        var unknown = Guid.NewGuid();

        await _cache.GetAsync(unknown, default);
        await _cache.GetAsync(unknown, default);

        _reads.Should().Equal(unknown, unknown);
        _cache.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_view_is_read_once_however_much_time_passes()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        _clock.UtcNow += TimeSpan.FromDays(1);
        await _cache.GetAsync(id, default);

        _reads.Should().Equal(id);
    }

    [Fact]
    public async Task The_view_of_a_removed_device_is_dropped_without_another_read()
    {
        var removed = Stored();
        var kept = Stored();
        Install(Row(removed), Row(kept));
        await _cache.GetAsync(removed, default);
        await _cache.GetAsync(kept, default);

        Install(Row(kept));

        _cache.Count.Should().Be(1);
    }

    [Fact]
    public async Task An_invalidation_during_a_read_stops_that_read_from_being_kept()
    {
        var id = Guid.NewGuid();
        var gate = new TaskCompletionSource<DeviceIngestView?>();
        var reads = 0;
        using var cache = new DeviceIngestViewCache(
            (_, _) => ++reads == 1 ? gate.Task : Task.FromResult<DeviceIngestView?>(ViewOf(id)),
            _clock,
            _bus,
            new DeviceIngestViewPending(),
            new FakeDeviceView());

        var inFlight = cache.GetAsync(id, default).AsTask();
        cache.Invalidate([id]);
        gate.SetResult(ViewOf(id));
        await inFlight;
        await cache.GetAsync(id, default);

        reads.Should().Be(2);
    }

    [Fact]
    public async Task The_empty_capability_slots_of_many_views_are_filled_by_one_load_and_sorted_by_name()
    {
        var first = ViewOf(Guid.NewGuid());
        var second = ViewOf(Guid.NewGuid());
        var without = ViewOf(Guid.NewGuid());
        var loads = new List<Guid[]>();
        using var cache = CapabilityCache(ids =>
        {
            loads.Add([.. ids]);
            return Task.FromResult(Capabilities((first.Id, "Zeta"), (first.Id, "Alpha"), (second.Id, "Power")));
        });

        await cache.FillCapabilitiesAsync([first, second, without, first], default);
        await cache.FillCapabilitiesAsync([first, second, without], default);

        loads.Should().ContainSingle().Which.Should().BeEquivalentTo(new[] { first.Id, second.Id, without.Id });
        first.Capabilities!.Value.Select(capability => capability.DisplayName).Should().Equal("Alpha", "Zeta");
        second.Capabilities!.Value.Should().ContainSingle().Which.DisplayName.Should().Be("Power");
        without.Capabilities!.Value.Should().BeEmpty();
    }

    [Fact]
    public async Task A_fill_that_arrives_after_its_view_was_dropped_does_not_bring_it_back()
    {
        var id = Stored();
        var rows = new TaskCompletionSource<ILookup<Guid, DeviceCapabilityResponse>>();
        using var cache = new DeviceIngestViewCache(
            (key, _) => Task.FromResult<DeviceIngestView?>(ViewOf(key)),
            _clock,
            _bus,
            new DeviceIngestViewPending(),
            new FakeDeviceView(),
            (_, _) => rows.Task);
        var dropped = await cache.GetAsync(id, default);

        var filling = cache.FillCapabilitiesAsync([dropped!], default);
        cache.Invalidate([id]);
        rows.SetResult(Capabilities((id, "Power")));
        await filling;

        cache.Count.Should().Be(0);
        var next = await cache.GetAsync(id, default);
        next.Should().NotBeSameAs(dropped);
        next!.Capabilities.Should().BeNull();
    }

    private DeviceIngestViewCache CapabilityCache(
        Func<IReadOnlyCollection<Guid>, Task<ILookup<Guid, DeviceCapabilityResponse>>> load) => new(
        (_, _) => Task.FromResult<DeviceIngestView?>(null),
        _clock,
        _bus,
        new DeviceIngestViewPending(),
        new FakeDeviceView(),
        (ids, _) => load(ids));

    private static ILookup<Guid, DeviceCapabilityResponse> Capabilities(params (Guid Device, string Name)[] rows) =>
        rows.ToLookup(row => row.Device, row => new DeviceCapabilityResponse(row.Name, row.Name, null, false, null, null));

    private void Install(params DeviceRow[] devices) => _devices.Set(DeviceState.Load(devices, _devices.TryGet()));

    private static DeviceRow Row(Guid id) => new(id, "device", "Light", null, []);

    private static DeviceRow Changed(Guid id) => Row(id) with { FreshnessTtlSecondsOverride = 30 };

    private Guid Stored(params Guid[] sourceIds)
    {
        var id = Guid.NewGuid();
        _rows[id] = ViewOf(id, sourceIds);
        return id;
    }

    internal static DeviceIngestView ViewOf(Guid id, params Guid[] sourceIds) => new()
    {
        Id = id,
        DeviceType = "Light",
        RetiredAtUtc = null,
        FreshnessTtlSecondsOverride = null,
        Sources = sourceIds
            .Select((source, index) => new DeviceSourceFacts(source, Guid.NewGuid(), $"ext-{index}", "Light", SourceHealth.Online, index, null))
            .ToArray(),
        ActiveSource = null,
        OutboundActiveDescriptor = null,
    };

    public void Dispose() => _cache.Dispose();
}
