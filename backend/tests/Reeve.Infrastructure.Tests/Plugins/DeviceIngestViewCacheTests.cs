using AwesomeAssertions;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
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
    private readonly InstalledDeviceState _installed = new();
    private readonly DeviceIngestViewCache _cache;
    private DeviceState _state = DeviceState.Load([], build: 1, threshold: 0);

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
            _installed);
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

        _bus.Published.Should().BeEmpty("peers learn an adopted source from the device pass, not from a hint");
    }

    [Fact]
    public void A_negative_entry_of_the_current_build_still_answers_unknown()
    {
        InstallFull(build: 5);
        var instanceId = Guid.NewGuid();
        _cache.RememberUnknownSource(instanceId, "unadopted", _cache.LookupToken);

        _cache.IsUnknownSource(instanceId, "unadopted").Should().BeTrue();
    }

    [Fact]
    public void A_negative_entry_of_an_older_build_does_not_hide_a_source()
    {
        InstallFull(build: 5);
        var instanceId = Guid.NewGuid();
        _cache.RememberUnknownSource(instanceId, "adopted-on-a-peer", _cache.LookupToken);

        InstallFull(build: 6);

        _cache.IsUnknownSource(instanceId, "adopted-on-a-peer").Should().BeFalse(
            "a pass installed since the lookup may have brought the source in");
    }

    [Fact]
    public void A_lookup_that_began_before_an_install_cannot_remember_an_entry_that_hides_the_source()
    {
        InstallFull(build: 5);
        var instanceId = Guid.NewGuid();
        var token = _cache.LookupToken;

        InstallFull(build: 6);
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
    public async Task A_cached_view_is_rebuilt_once_its_device_has_a_new_structure_version()
    {
        var id = Stored();
        InstallFull(build: 1, id);
        await _cache.GetAsync(id, default);

        InstallReloaded(build: 2, id);
        await _cache.GetAsync(id, default);
        await _cache.GetAsync(id, default);

        _reads.Should().Equal(id, id);
        _bus.Published.Should().BeEmpty("a version install reaches every replica by itself");
    }

    [Fact]
    public async Task A_view_whose_version_did_not_change_is_served_from_cache()
    {
        var kept = Stored();
        var other = Stored();
        InstallFull(build: 1, kept, other);
        await _cache.GetAsync(kept, default);

        InstallReloaded(build: 2, other);
        await _cache.GetAsync(kept, default);

        _reads.Should().Equal(kept);
    }

    [Fact]
    public async Task A_view_loaded_while_a_new_version_is_installed_is_rebuilt_on_the_next_read()
    {
        var id = Guid.NewGuid();
        InstallFull(build: 1, id);
        var gate = new TaskCompletionSource<DeviceIngestView?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        using var cache = new DeviceIngestViewCache(
            (_, _) => ++reads == 1 ? gate.Task : Task.FromResult<DeviceIngestView?>(ViewOf(id)),
            _clock, _bus, new DeviceIngestViewPending(), _installed);
        var inFlight = cache.GetAsync(id, default).AsTask();

        InstallReloaded(build: 2, id);
        gate.SetResult(ViewOf(id));
        await inFlight;
        await cache.GetAsync(id, default);
        await cache.GetAsync(id, default);

        reads.Should().Be(2, "the first load may have read the rows before the commit the new version stands for");
    }

    [Fact]
    public async Task A_device_the_new_state_no_longer_has_is_read_again_and_answers_null()
    {
        var id = Stored();
        InstallFull(build: 1, id);
        await _cache.GetAsync(id, default);

        _rows.Remove(id);
        InstallFull(build: 2);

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
            (_, _) => { reads++; return gate.Task; }, _clock, _bus, new DeviceIngestViewPending(), new InstalledDeviceState());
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
            new InstalledDeviceState());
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
    public async Task A_view_a_lost_hint_left_stale_is_read_again_after_the_backstop_ttl()
    {
        var id = Stored();
        await _cache.GetAsync(id, default);

        _clock.UtcNow += DeviceIngestViewCache.BackstopTtl - TimeSpan.FromSeconds(1);
        await _cache.GetAsync(id, default);
        _reads.Should().Equal(id);

        _clock.UtcNow += TimeSpan.FromSeconds(2);
        await _cache.GetAsync(id, default);
        _reads.Should().Equal(id, id);
    }

    [Fact]
    public async Task Expired_views_of_devices_nobody_reads_again_are_swept()
    {
        var gone = Stored();
        var live = Stored();
        await _cache.GetAsync(gone, default);

        _clock.UtcNow += DeviceIngestViewCache.BackstopTtl + TimeSpan.FromSeconds(1);
        await _cache.GetAsync(live, default);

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
            new InstalledDeviceState());

        var inFlight = cache.GetAsync(id, default).AsTask();
        cache.Invalidate([id]);
        gate.SetResult(ViewOf(id));
        await inFlight;
        await cache.GetAsync(id, default);

        reads.Should().Be(2);
    }

    private void InstallFull(long build, params Guid[] devices)
    {
        _state = DeviceState.Load([.. devices.Select(Row)], build, threshold: 0);
        _installed.Install(_state);
    }

    private void InstallReloaded(long build, params Guid[] reloaded)
    {
        _state = _state.WithReloaded(reloaded.ToHashSet(), [.. reloaded.Select(Row)], build, threshold: 0);
        _installed.Install(_state);
    }

    private static DeviceRow Row(Guid id) => new(id, "device", "Light", null, []);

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
        FreshnessTtlSecondsOverride = null,
        Sources = sourceIds
            .Select((source, index) => new DeviceIngestSource(source, $"ext-{index}", SourceHealth.Online, index, null))
            .ToArray(),
        ActiveSource = null,
        OutboundActiveDescriptor = null,
    };

    public void Dispose() => _cache.Dispose();
}
