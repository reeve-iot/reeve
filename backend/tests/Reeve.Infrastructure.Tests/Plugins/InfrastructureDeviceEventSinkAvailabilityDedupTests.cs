using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkAvailabilityDedupTests
{
    [Fact]
    public async Task Repeated_unknown_source_reports_share_one_lookup_within_negative_cache_window()
    {
        var instanceId = Guid.NewGuid();
        const string sourceKey = "unknown-source";
        var clock = new TestClock(new DateTimeOffset(2026, 10, 3, 10, 0, 0, TimeSpan.Zero));
        var runtime = Substitute.For<IPluginDeviceRuntimeService>();
        runtime.FindByExternalIdAsync(instanceId, sourceKey, Arg.Any<CancellationToken>())
            .Returns((PluginDeviceRuntimeResolution?)null);

        var services = new ServiceCollection();
        Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
        services.AddGateAnnouncementFakes();
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(Substitute.For<ITelemetryLastValueStore>());
        services.AddSingleton(runtime);
        services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
        services.AddDbContext<ReeveDbContext>(options =>
            options.UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused"));
        services.AddSingleton(new DeviceIngestViewCache(
            (_, _) => Task.FromResult<DeviceIngestView?>(null),
            clock,
            new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new InstalledDeviceState()));
        using var provider = services.BuildServiceProvider();

        await using var sink = new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

        await sink.DeviceAvailabilityChangedAsync(sourceKey, online: true, CancellationToken.None);
        await sink.DeviceAvailabilityChangedAsync(sourceKey, online: true, CancellationToken.None);
        await sink.DeviceAvailabilityChangedAsync(sourceKey, online: false, CancellationToken.None);

        await runtime.Received(1).FindByExternalIdAsync(
            instanceId, sourceKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unchanged_availability_is_suppressed_until_ttl_then_reasserts_and_a_flip_is_written_once()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Runtime.ReassertSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online,
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(1);

        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(1).NotifyDeviceAvailabilityChangedAsync(
            Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());

        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(1).NotifyDeviceAvailabilityChangedAsync(
            Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());

        fixture.Clock.UtcNow += TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await fixture.Runtime.Received(1).ReassertSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online,
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(2).NotifyDeviceAvailabilityChangedAsync(
            Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>());

        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: false, CancellationToken.None);
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(3).NotifyDeviceAvailabilityChangedAsync(
            Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Offline, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task Thirty_one_seconds_stays_suppressed_but_reports_after_five_minutes_reassert()
    {
        await using var fixture = await CreateFixtureAsync();

        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        fixture.Clock.UtcNow += TimeSpan.FromSeconds(31);
        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await fixture.Runtime.DidNotReceive().ReassertSourceHealthAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ContractSourceHealth>(),
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(1).NotifyDeviceAvailabilityChangedAsync(
            Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>());

        fixture.Clock.UtcNow += TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(20);
        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await fixture.Runtime.DidNotReceive().ReassertSourceHealthAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ContractSourceHealth>(),
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());

        fixture.Clock.UtcNow += TimeSpan.FromSeconds(10);
        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await fixture.Runtime.Received(1).ReassertSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online,
            Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online,
            Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(1).NotifyDeviceAvailabilityChangedAsync(
            Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ShouldEvictIngestView_is_true_when_the_stored_health_is_absent_or_differs_from_the_report()
    {
        InfrastructureDeviceEventSink.ShouldEvictIngestView(SourceHealth.Online, ContractSourceHealth.Online).Should().BeFalse();
        InfrastructureDeviceEventSink.ShouldEvictIngestView(SourceHealth.Offline, ContractSourceHealth.Online).Should().BeTrue();
        InfrastructureDeviceEventSink.ShouldEvictIngestView(null, ContractSourceHealth.Online).Should().BeTrue();
    }

    [Fact]
    public async Task State_report_keeps_the_ingest_view_when_the_stored_health_matches_the_report()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, recordInvalidatesView: false);

        await fixture.ReportStateAsync();

        fixture.ViewLoads.Value.Should().Be(1, "the dedup read loads the view once and the batch reuses it");
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task State_report_evicts_the_ingest_view_when_the_stored_health_differs_from_the_report()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Offline, recordInvalidatesView: false);

        await fixture.ReportStateAsync();

        fixture.ViewLoads.Value.Should().Be(2, "the health write moved the stored value, so the batch must reload the view");
    }

    [Fact]
    public async Task State_report_after_an_out_of_band_flip_writes_the_health_back_and_reloads_the_view()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, recordInvalidatesView: false);
        await fixture.ReportStateAsync();

        fixture.SetStoredHealthOutOfBand(ContractSourceHealth.Offline);
        await fixture.ReportStateAsync();

        await fixture.Runtime.Received(2).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        fixture.ViewLoads.Value.Should().Be(3, "the second report reloads for the dedup read and again after the evict");
    }

    [Fact]
    public async Task A_removed_device_leaves_no_resolution_behind_however_often_its_topic_was_renamed()
    {
        await using var fixture = await CreateFixtureAsync();
        var resolution = new PluginDeviceRuntimeResolution(
            fixture.LogicalDeviceId, fixture.SourceId, fixture.SourceKey, false, false);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, resolution);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, resolution with { DeviceSourceId = Guid.NewGuid() });
        fixture.Sink.CacheLogicalSource("other-source", resolution with { DeviceSourceId = Guid.NewGuid() });
        fixture.Sink.KnownLogicalSourceCount.Should().Be(2, "a rediscovery replaces the entry of its source");
        using (var scope = fixture.Provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.LogicalDevices.RemoveRange(db.LogicalDevices);
            await db.SaveChangesAsync();
        }

        await fixture.Sink.DeviceRemovedAsync(fixture.SourceKey, CancellationToken.None);

        fixture.Sink.KnownLogicalSourceCount.Should().Be(1, "only the unrelated source stays cached");
    }

    private const string TopicAlias = "health_light";

    private static Task PushesSentAsync(SinkFixture fixture) =>
        Spin.UntilAsync(() => fixture.Sink.PendingRealtimePushCount == 0);

    [Fact]
    public async Task Availability_reported_by_the_discovery_topic_resolves_the_source_without_a_lookup()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.DidNotReceive().FindByExternalIdAsync(Arg.Any<Guid>(), TopicAlias, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Discovery_caches_the_device_source_topic_as_its_lookup_alias()
    {
        await using var fixture = await CreateFixtureAsync();
        var discovered = new DiscoveredUnknownDevice(fixture.SourceKey, "Sensor", TopicAlias);
        fixture.Runtime.SyncDiscoveredDeviceAsync(
                Arg.Any<PluginDeviceRuntimeDiscoveryRequest>(),
                Arg.Any<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceCapabilityDto>>(),
                Arg.Any<ContractSourceHealth>(),
                Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>())
            .Returns(fixture.Resolution);

        await fixture.Sink.DeviceDiscoveredAsync(discovered, CancellationToken.None);
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.DidNotReceive().FindByExternalIdAsync(Arg.Any<Guid>(), TopicAlias, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Discovery_keeps_the_stored_type_in_the_ownership_index_when_the_reported_type_is_refused()
    {
        var ownership = Substitute.For<IPluginDeviceOwnershipIndex>();
        await using var fixture = await CreateFixtureAsync(ownershipIndex: ownership, logicalDeviceType: "Unknown");
        fixture.Runtime.SyncDiscoveredDeviceAsync(
                Arg.Any<PluginDeviceRuntimeDiscoveryRequest>(),
                Arg.Any<IReadOnlyCollection<Reeve.Contracts.Devices.DeviceCapabilityDto>>(),
                Arg.Any<ContractSourceHealth>(),
                Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>())
            .Returns(fixture.Resolution);

        await fixture.Sink.DeviceDiscoveredAsync(new DiscoveredUnknownDevice(fixture.SourceKey, "Sensor", null), CancellationToken.None);

        ownership.Received(1).Upsert(fixture.SourceKey, Arg.Is<OwnedDevice>(owned =>
            owned.LogicalDeviceId == fixture.LogicalDeviceId && owned.DeviceType == "Sensor"));
    }

    [Fact]
    public async Task State_reported_by_the_discovery_topic_resolves_the_source()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, recordInvalidatesView: false);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        await fixture.ReportStateAsync(TopicAlias);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task State_report_after_owner_moves_resolves_a_discovery_topic_again_by_source_id()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, recordInvalidatesView: false);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);

        await fixture.ReportStateAsync(TopicAlias);
        fixture.MoveOwner(moved);
        await fixture.ReportStateAsync(TopicAlias);

        await fixture.Runtime.Received(1).FindByExternalIdAsync(
            Arg.Any<Guid>(), fixture.SourceKey, Arg.Any<CancellationToken>());
        await fixture.Runtime.DidNotReceive().FindByExternalIdAsync(
            Arg.Any<Guid>(), TopicAlias, Arg.Any<CancellationToken>());
        await fixture.Runtime.Received(2).RecordSourceHealthAsync(
            moved.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task State_report_retries_a_topic_after_the_new_owners_view_is_temporarily_missing()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, recordInvalidatesView: false);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);
        fixture.ReturnNullForNextViews(moved.LogicalDeviceId, 2);

        await fixture.ReportStateAsync(TopicAlias);
        await fixture.ReportStateAsync(TopicAlias);

        await fixture.Runtime.Received(2).RecordSourceHealthAsync(
            moved.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.Received(2).FindByExternalIdAsync(
            Arg.Any<Guid>(), fixture.SourceKey, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_realtime_push_that_hangs_does_not_hold_up_the_next_state_batch()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, simulateMidBatchMerge: true);
        fixture.StateWriteInterceptor!.StateWriteResult = 1;
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pushes = 0;
        fixture.Notifier.NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref pushes);
                return hanging.Task;
            });

        try
        {
            await fixture.Sink.DeviceStateChangedAsync(fixture.SourceKey, "{\"level\":1}", CancellationToken.None);
            await Spin.UntilAsync(() => Volatile.Read(ref pushes) == 1);
            var writesBeforeSecond = fixture.StateWriteInterceptor.StateWriteLogicalDeviceIds.Count;
            await fixture.Sink.DeviceStateChangedAsync(fixture.SourceKey, "{\"level\":2}", CancellationToken.None);
            await Spin.UntilAsync(() => fixture.Sink.PendingRealtimePushCount == 2,
                because: "the second batch is stored and its push queued while the first push still hangs");

            fixture.StateWriteInterceptor.StateWriteLogicalDeviceIds.Count.Should().BeGreaterThan(writesBeforeSecond);
            Volatile.Read(ref pushes).Should().Be(1);
        }
        finally
        {
            hanging.TrySetResult();
        }

        await Spin.UntilAsync(() => fixture.Sink.PendingStateUpdateCount == 0);
        Volatile.Read(ref pushes).Should().Be(2);
    }

    [Fact]
    public async Task An_offline_report_is_pushed_after_the_online_push_the_queue_still_holds_for_the_device()
    {
        await using var fixture = await CreateFixtureAsync();
        var hanging = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        fixture.Runtime.RecordSourceHealthAsync(
                fixture.LogicalDeviceId, fixture.SourceId, Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(),
                Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>())
            .Returns(call =>
            {
                var health = call.ArgAt<ContractSourceHealth>(2);
                var deferPush = call.ArgAt<Action<Func<CancellationToken, Task>>?>(5);
                if (deferPush is null)
                {
                    order.Enqueue($"inline:{health}");
                    return Task.CompletedTask;
                }
                deferPush(_ =>
                {
                    order.Enqueue($"logical:{health}");
                    return health == ContractSourceHealth.Online ? hanging.Task : Task.CompletedTask;
                });
                return Task.CompletedTask;
            });
        fixture.Notifier.NotifyDeviceAvailabilityChangedAsync(Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                order.Enqueue("availability");
                return Task.CompletedTask;
            });

        try
        {
            await fixture.Sink.DeviceStateChangedAsync(fixture.SourceKey, "{not json", CancellationToken.None);
            await Spin.UntilAsync(() => order.Contains("logical:Online"),
                because: "the state batch queued the device's Online push and it hangs on the backplane");
            await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: false, CancellationToken.None);

            order.Should().Equal(["logical:Online"], "the Offline report must wait behind the device's queued Online push");
        }
        finally
        {
            hanging.TrySetResult();
        }

        await PushesSentAsync(fixture);
        order.Should().Equal("logical:Online", "logical:Offline", "availability");
    }

    [Fact]
    public async Task An_availability_push_is_stamped_with_the_device_row_so_a_lagging_clock_cannot_stamp_it_older_than_the_last_change()
    {
        await using var fixture = await CreateFixtureAsync();
        var lastChange = fixture.Clock.UtcNow;
        var pushed = new System.Collections.Concurrent.ConcurrentQueue<DeviceAvailabilityChangedEvent>();
        fixture.Notifier.NotifyDeviceAvailabilityChangedAsync(Arg.Do<DeviceAvailabilityChangedEvent>(pushed.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        fixture.Clock.UtcNow = lastChange - TimeSpan.FromMinutes(5);

        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);
        await PushesSentAsync(fixture);

        pushed.Should().ContainSingle().Which.UpdatedAtUtc.Should().Be(lastChange,
            "the device last changed after this replica's clock reading, so its push must not look older than that change");
    }

    [Fact]
    public async Task State_report_keeps_a_topic_alias_after_its_source_is_merged_mid_batch()
    {
        await using var fixture = await CreateFixtureAsync(simulateMidBatchMerge: true);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.StateWriteInterceptor!.OnStateUpsert = () => fixture.MoveOwner(moved);

        await fixture.ReportJsonStateAsync(TopicAlias, "{}");
        fixture.StateWriteInterceptor.OnStateUpsert = null;
        fixture.StateWriteInterceptor.StateWriteResult = 1;
        await fixture.ReportJsonStateAsync(TopicAlias, "{}");

        fixture.StateWriteInterceptor.StateWriteLogicalDeviceIds.Should().Equal(fixture.LogicalDeviceId, moved.LogicalDeviceId);
    }

    [Fact]
    public async Task A_source_id_miss_keeps_its_topic_alias_resolvable()
    {
        await using var fixture = await CreateFixtureAsync(ContractSourceHealth.Online, recordInvalidatesView: false);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);

        await fixture.ReportStateAsync(fixture.SourceKey);
        await fixture.ReportStateAsync(TopicAlias);

        await fixture.Runtime.Received(2).RecordSourceHealthAsync(
            moved.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_non_alias_key_miss_still_resolves_the_source()
    {
        await using var fixture = await CreateFixtureAsync();
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);

        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            moved.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_topic_alias_is_dropped_when_its_source_was_removed_after_a_move()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);
        fixture.RemoveSourceOnRefresh();

        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        fixture.Sink.KnownAliasCount.Should().Be(0);
        await fixture.Runtime.DidNotReceive().RecordSourceHealthAsync(
            moved.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_discovery_rename_during_owner_refresh_keeps_the_new_topic()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<PluginDeviceRuntimeResolution?>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Runtime.FindByExternalIdAsync(fixture.InstanceId, fixture.SourceKey, Arg.Any<CancellationToken>())
            .Returns(_ => { refreshStarted.TrySetResult(); return releaseRefresh.Task; });

        var report = fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);
        await Task.WhenAny(refreshStarted.Task, report);
        refreshStarted.Task.IsCompleted.Should().BeTrue("the report must look the owner up again");
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, moved, "renamed_topic");
        releaseRefresh.SetResult(moved);
        await report;

        fixture.Sink.KnownAliasCount.Should().Be(1);
        await fixture.Sink.DeviceAvailabilityChangedAsync("renamed_topic", online: false, CancellationToken.None);
        fixture.Runtime.ClearReceivedCalls();
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);
        await fixture.Runtime.DidNotReceive().RecordSourceHealthAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task An_event_reported_by_the_discovery_topic_reaches_the_device()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        await fixture.Sink.DeviceEventOccurredAsync(
            TopicAlias,
            new DeviceEventOccurredEvent(
                Guid.Empty,
                DeviceEventTypeTokens.ButtonDoubleClick,
                new DeviceEventPayload(ButtonIndex: 1),
                fixture.Clock.UtcNow));

        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(1).NotifyDeviceEventOccurredAsync(
            Arg.Is<DeviceEventOccurredEvent>(e => e.DeviceId == fixture.LogicalDeviceId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_event_report_after_owner_moves_resolves_a_discovery_topic_again_by_source_id()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);

        await fixture.Sink.DeviceEventOccurredAsync(
            TopicAlias,
            new DeviceEventOccurredEvent(
                Guid.Empty,
                DeviceEventTypeTokens.ButtonDoubleClick,
                new DeviceEventPayload(ButtonIndex: 1),
                fixture.Clock.UtcNow));

        await fixture.Runtime.Received(1).FindByExternalIdAsync(
            Arg.Any<Guid>(), fixture.SourceKey, Arg.Any<CancellationToken>());
        await fixture.Runtime.DidNotReceive().FindByExternalIdAsync(
            Arg.Any<Guid>(), TopicAlias, Arg.Any<CancellationToken>());
        await PushesSentAsync(fixture);
        await fixture.Notifier.Received(1).NotifyDeviceEventOccurredAsync(
            Arg.Is<DeviceEventOccurredEvent>(e => e.DeviceId == moved.LogicalDeviceId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Availability_report_after_owner_moves_resolves_a_discovery_topic_again_by_source_id()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var moved = fixture.Resolution with { LogicalDeviceId = Guid.NewGuid() };
        fixture.MoveOwner(moved);

        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).FindByExternalIdAsync(
            Arg.Any<Guid>(), fixture.SourceKey, Arg.Any<CancellationToken>());
        await fixture.Runtime.DidNotReceive().FindByExternalIdAsync(
            Arg.Any<Guid>(), TopicAlias, Arg.Any<CancellationToken>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            moved.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_rediscovery_under_a_new_topic_moves_the_alias()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, "old_name");
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, "new_name");

        fixture.Sink.KnownLogicalSourceCount.Should().Be(2, "the source id and its one current alias");
        fixture.Sink.KnownAliasCount.Should().Be(1);

        await fixture.Sink.DeviceAvailabilityChangedAsync("old_name", online: true, CancellationToken.None);
        await fixture.Runtime.DidNotReceive().RecordSourceHealthAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());

        await fixture.Sink.DeviceAvailabilityChangedAsync("new_name", online: true, CancellationToken.None);
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_database_recache_without_an_alias_keeps_the_discovered_alias()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution);
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.DidNotReceive().FindByExternalIdAsync(Arg.Any<Guid>(), TopicAlias, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_source_id_taking_over_another_devices_alias_resolves_to_the_source()
    {
        await using var fixture = await CreateFixtureAsync();
        var first = fixture.Resolution;
        var second = first with { LogicalDeviceId = Guid.NewGuid(), DeviceSourceId = Guid.NewGuid(), ExternalId = "second" };
        fixture.AddOtherDevice(first);
        fixture.AddOtherDevice(second);
        fixture.Sink.CacheLogicalSource("first", first, "second");
        fixture.Sink.CacheLogicalSource("second", second);
        fixture.Sink.CacheLogicalSource("first", first, "second");

        await fixture.Sink.DeviceAvailabilityChangedAsync("second", online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            second.LogicalDeviceId, second.DeviceSourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.DidNotReceive().RecordSourceHealthAsync(
            first.LogicalDeviceId, first.DeviceSourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task Friendly_name_swap_leaves_both_devices_resolvable()
    {
        await using var fixture = await CreateFixtureAsync();
        var first = fixture.Resolution;
        var second = first with { LogicalDeviceId = Guid.NewGuid(), DeviceSourceId = Guid.NewGuid(), ExternalId = "second" };
        fixture.AddOtherDevice(first);
        fixture.AddOtherDevice(second);
        fixture.Sink.CacheLogicalSource("first", first, "alpha");
        fixture.Sink.CacheLogicalSource("second", second, "beta");
        fixture.Sink.CacheLogicalSource("first", first, "beta");
        fixture.Sink.CacheLogicalSource("second", second, "alpha");

        await fixture.Sink.DeviceAvailabilityChangedAsync("alpha", online: true, CancellationToken.None);
        await fixture.Sink.DeviceAvailabilityChangedAsync("beta", online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            first.LogicalDeviceId, first.DeviceSourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            second.LogicalDeviceId, second.DeviceSourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task Rediscovery_with_the_same_alias_keeps_it_resolvable()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        var aliasesBefore = fixture.Sink.KnownAliasCount;

        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        fixture.Sink.KnownAliasCount.Should().Be(aliasesBefore);
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_topic_equal_to_the_source_id_or_another_sources_id_is_not_cached_as_an_alias()
    {
        await using var fixture = await CreateFixtureAsync();
        var other = fixture.Resolution with { DeviceSourceId = Guid.NewGuid() };
        fixture.Sink.CacheLogicalSource("other-source", other);

        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, fixture.SourceKey);
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, "other-source");

        fixture.Sink.KnownAliasCount.Should().Be(0);
        fixture.Sink.KnownLogicalSourceCount.Should().Be(2);
    }

    [Fact]
    public async Task A_removed_device_leaves_no_alias_behind_whether_reported_by_its_id_or_its_topic()
    {
        foreach (var reportedBy in new[] { "source-1", TopicAlias })
        {
            await using var fixture = await CreateFixtureAsync();
            fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
            fixture.Sink.KnownLogicalSourceCount.Should().Be(2);
            using (var scope = fixture.Provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                db.LogicalDevices.RemoveRange(db.LogicalDevices);
                await db.SaveChangesAsync();
            }

            await fixture.Sink.DeviceRemovedAsync(reportedBy, CancellationToken.None);

            fixture.Sink.KnownLogicalSourceCount.Should().Be(0, "reported by {0}", reportedBy);
            fixture.Sink.KnownAliasCount.Should().Be(0, "reported by {0}", reportedBy);
        }
    }

    [Fact]
    public async Task An_alias_missed_before_discovery_resolves_as_soon_as_discovery_adds_it()
    {
        await using var fixture = await CreateFixtureAsync();
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);
        await fixture.Runtime.DidNotReceive().RecordSourceHealthAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());

        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_report_under_a_padded_alias_resolves_to_the_source_the_alias_names()
    {
        await using var fixture = await CreateFixtureAsync();
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        await fixture.Sink.DeviceAvailabilityChangedAsync($" {TopicAlias} ", online: true, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_rehome_reported_under_the_alias_moves_the_source_under_both_of_its_ids()
    {
        var gate = Substitute.For<IDeviceModelGate>();
        await using var fixture = await CreateFixtureAsync(modelGate: gate);
        var target = Guid.NewGuid();
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Sensor, []);
        gate.ApplyAsync(fixture.SourceId, ModelChangeOrigin.CapabilitiesChanged, Arg.Any<Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor>(), Arg.Any<CancellationToken>())
            .Returns(new DeviceModelGateResult(ModelChangePathKind.Structural, null, descriptor, new HashSet<string>())
            {
                Rehome = new DeviceModelRehomeResult(fixture.LogicalDeviceId, target, TargetCreated: false, OldRetired: false),
            });
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        await fixture.Sink.DeviceCapabilitiesChangedAsync(TopicAlias, descriptor, CancellationToken.None);
        await fixture.Sink.DeviceAvailabilityChangedAsync(TopicAlias, online: true, CancellationToken.None);
        await fixture.Sink.DeviceAvailabilityChangedAsync(fixture.SourceKey, online: false, CancellationToken.None);

        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            target, fixture.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.Received(1).RecordSourceHealthAsync(
            target, fixture.SourceId, ContractSourceHealth.Offline, Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
        await fixture.Runtime.DidNotReceive().RecordSourceHealthAsync(
            fixture.LogicalDeviceId, fixture.SourceId, Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>());
    }

    [Fact]
    public async Task A_rehome_reported_under_the_alias_re_points_the_ownership_index_of_the_stored_id()
    {
        var gate = Substitute.For<IDeviceModelGate>();
        var ownership = Substitute.For<IPluginDeviceOwnershipIndex>();
        await using var fixture = await CreateFixtureAsync(modelGate: gate, ownershipIndex: ownership);
        var target = Guid.NewGuid();
        var descriptor = new Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Sensor, []);
        gate.ApplyAsync(fixture.SourceId, ModelChangeOrigin.CapabilitiesChanged, Arg.Any<Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor>(), Arg.Any<CancellationToken>())
            .Returns(new DeviceModelGateResult(ModelChangePathKind.Structural, null, descriptor, new HashSet<string>())
            {
                Rehome = new DeviceModelRehomeResult(fixture.LogicalDeviceId, target, TargetCreated: false, OldRetired: false),
            });
        fixture.Sink.CacheLogicalSource(fixture.SourceKey, fixture.Resolution, TopicAlias);

        await fixture.Sink.DeviceCapabilitiesChangedAsync(TopicAlias, descriptor, CancellationToken.None);

        ownership.Received(1).Upsert(fixture.SourceKey, Arg.Is<OwnedDevice>(owned => owned.LogicalDeviceId == target));
        ownership.DidNotReceive().Upsert(TopicAlias, Arg.Any<OwnedDevice>());
    }

    private static async Task<SinkFixture> CreateFixtureAsync(
        ContractSourceHealth storedHealth = ContractSourceHealth.Offline,
        bool recordInvalidatesView = true,
        bool simulateMidBatchMerge = false,
        IDeviceModelGate? modelGate = null,
        IPluginDeviceOwnershipIndex? ownershipIndex = null,
        string logicalDeviceType = "Sensor")
    {
        var instanceId = Guid.NewGuid();
        var logicalDeviceId = Guid.NewGuid();
        const string sourceKey = "source-1";
        var clock = new TestClock(new DateTimeOffset(2026, 10, 3, 10, 0, 0, TimeSpan.Zero));
        var source = new DeviceSource(instanceId, sourceKey, "Sensor", null, clock.UtcNow);
        var sourceId = source.Id;
        var runtime = Substitute.For<IPluginDeviceRuntimeService>();
        var cachedHealth = storedHealth;
        var viewLoads = new StrongBox<int>();
        var otherViews = new System.Collections.Concurrent.ConcurrentDictionary<Guid, DeviceIngestView>();
        var nullViews = new System.Collections.Concurrent.ConcurrentDictionary<Guid, int>();
        var stateWriteInterceptor = simulateMidBatchMerge ? new StateWriteInterceptor() : null;
        DeviceIngestViewCache? ingestViewCache = null;
        runtime.FindByExternalIdAsync(instanceId, sourceKey, Arg.Any<CancellationToken>())
            .Returns(new PluginDeviceRuntimeResolution(logicalDeviceId, sourceId, sourceKey, false, false));
        runtime.FindByExternalIdAsync(instanceId, Arg.Is<string>(key => key != sourceKey), Arg.Any<CancellationToken>())
            .Returns((PluginDeviceRuntimeResolution?)null);
        runtime.RecordSourceHealthAsync(
                logicalDeviceId, sourceId, Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>(), Arg.Any<Action<Func<CancellationToken, Task>>?>())
            .Returns(call =>
            {
                cachedHealth = call.ArgAt<ContractSourceHealth>(2);
                if (recordInvalidatesView) ingestViewCache?.Invalidate([logicalDeviceId]);
                return Task.CompletedTask;
            });

        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var services = new ServiceCollection();
        Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
        services.AddGateAnnouncementFakes();
        if (modelGate is not null) services.AddSingleton(modelGate);
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(Substitute.For<ITelemetryLastValueStore>());
        services.AddSingleton(runtime);
        services.AddSingleton(notifier);
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<ReeveDbContext>(options =>
        {
            if (stateWriteInterceptor is null) options.UseInMemoryDatabase(databaseName);
            else options.UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused")
                .AddInterceptors(new ConnectionOpenInterceptor(), stateWriteInterceptor);
        });
        ingestViewCache = new DeviceIngestViewCache(
            (id, cancellationToken) =>
            {
                viewLoads.Value++;
                if (nullViews.TryGetValue(id, out var remaining) && remaining > 0)
                {
                    if (remaining == 1) nullViews.TryRemove(id, out _);
                    else nullViews[id] = remaining - 1;
                    return Task.FromResult<DeviceIngestView?>(null);
                }
                return Task.FromResult<DeviceIngestView?>(otherViews.TryGetValue(id, out var other)
                    ? other
                    : AvailabilityView(logicalDeviceId, sourceId, sourceKey, cachedHealth));
            },
            clock,
            new FakeClusterBus(),
            new DeviceIngestViewPending(),
            new InstalledDeviceState());
        services.AddSingleton(ingestViewCache);
        var provider = services.BuildServiceProvider();

        var device = new LogicalDevice(logicalDeviceId, logicalDeviceType, logicalDeviceType, null, source, clock.UtcNow);
        device.RecordSourceHealth(source.Id, (Reeve.Domain.Entities.SourceHealth)storedHealth, clock.UtcNow);
        if (stateWriteInterceptor is null)
        {
            await using var db = provider.GetRequiredService<ReeveDbContext>();
            db.LogicalDevices.Add(device);
            await db.SaveChangesAsync();
        }

        var sink = new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
            ownershipIndex: ownershipIndex);

        return new SinkFixture(
            provider, sink, runtime, notifier, clock, instanceId, logicalDeviceId, sourceId, sourceKey, viewLoads,
            health =>
            {
                cachedHealth = health;
                ingestViewCache.Invalidate([logicalDeviceId]);
            },
            other => otherViews[other.LogicalDeviceId] = AvailabilityView(
                other.LogicalDeviceId, other.DeviceSourceId, other.ExternalId, ContractSourceHealth.Offline),
            (id, count) => nullViews[id] = count,
            () => runtime.FindByExternalIdAsync(instanceId, sourceKey, Arg.Any<CancellationToken>())
                .Returns((PluginDeviceRuntimeResolution?)null),
            stateWriteInterceptor,
            moved =>
            {
                runtime.FindByExternalIdAsync(instanceId, sourceKey, Arg.Any<CancellationToken>()).Returns(moved);
                otherViews[logicalDeviceId] = new DeviceIngestView
                {
                    Id = logicalDeviceId,
                    DeviceType = "Sensor",
                    FreshnessTtlSecondsOverride = null,
                    Sources = [],
                    ActiveSource = null,
                    OutboundActiveDescriptor = null,
                };
                otherViews[moved.LogicalDeviceId] = AvailabilityView(
                    moved.LogicalDeviceId, moved.DeviceSourceId, sourceKey, ContractSourceHealth.Offline);
                ingestViewCache.Invalidate([logicalDeviceId, moved.LogicalDeviceId]);
            });
    }

    private static DeviceIngestView AvailabilityView(
        Guid logicalDeviceId,
        Guid sourceId,
        string sourceKey,
        ContractSourceHealth health)
    {
        var source = new DeviceIngestSource(sourceId, sourceKey, (Reeve.Domain.Entities.SourceHealth)health, 0, null);
        return new DeviceIngestView
        {
            Id = logicalDeviceId,
            DeviceType = "Sensor",
            FreshnessTtlSecondsOverride = null,
            Sources = [source],
            ActiveSource = source,
            OutboundActiveDescriptor = null,
        };
    }

    private sealed class SinkFixture(
        ServiceProvider provider,
        InfrastructureDeviceEventSink sink,
        IPluginDeviceRuntimeService runtime,
        IDeviceRealtimeNotifier notifier,
        TestClock clock,
        Guid instanceId,
        Guid logicalDeviceId,
        Guid sourceId,
        string sourceKey,
        StrongBox<int> viewLoads,
        Action<ContractSourceHealth> setStoredHealth,
        Action<PluginDeviceRuntimeResolution> addOtherDevice,
        Action<Guid, int> returnNullForNextViews,
        Action removeSourceOnRefresh,
        StateWriteInterceptor? stateWriteInterceptor,
        Action<PluginDeviceRuntimeResolution> moveOwner) : IAsyncDisposable
    {
        public ServiceProvider Provider { get; } = provider;
        public InfrastructureDeviceEventSink Sink { get; } = sink;
        public IPluginDeviceRuntimeService Runtime { get; } = runtime;
        public IDeviceRealtimeNotifier Notifier { get; } = notifier;
        public TestClock Clock { get; } = clock;
        public Guid LogicalDeviceId { get; } = logicalDeviceId;
        public Guid SourceId { get; } = sourceId;
        public string SourceKey { get; } = sourceKey;
        public Guid InstanceId { get; } = instanceId;
        public StateWriteInterceptor? StateWriteInterceptor { get; } = stateWriteInterceptor;

        public PluginDeviceRuntimeResolution Resolution =>
            new(LogicalDeviceId, SourceId, SourceKey, false, false);
        public StrongBox<int> ViewLoads { get; } = viewLoads;

        public void SetStoredHealthOutOfBand(ContractSourceHealth health) => setStoredHealth(health);

        public void AddOtherDevice(PluginDeviceRuntimeResolution resolution) => addOtherDevice(resolution);

        public void MoveOwner(PluginDeviceRuntimeResolution resolution) => moveOwner(resolution);

        public void ReturnNullForNextViews(Guid logicalDeviceId, int count) => returnNullForNextViews(logicalDeviceId, count);

        public void RemoveSourceOnRefresh() => removeSourceOnRefresh();

        public async Task ReportStateAsync(string? reportedBy = null)
        {
            await Sink.DeviceStateChangedAsync(reportedBy ?? SourceKey, "{not json", CancellationToken.None);
            await WaitForDrainAsync();
        }

        public async Task ReportJsonStateAsync(string reportedBy, string json)
        {
            await Sink.DeviceStateChangedAsync(reportedBy, json, CancellationToken.None);
            await WaitForDrainAsync();
        }

        private async Task WaitForDrainAsync()
        {
            try { await Spin.UntilAsync(() => Sink.PendingStateUpdateCount == 0, TimeSpan.FromMinutes(2)); }
            catch (TimeoutException)
            {
                throw new TimeoutException($"The sink never drained {Sink.PendingStateUpdateCount} pending state update(s); its batch loop is stalled or retrying.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Sink.DisposeAsync();
            Provider.Dispose();
        }
    }

    private sealed class StateWriteInterceptor : DbCommandInterceptor
    {
        public Action? OnStateUpsert { get; set; }
        public long StateWriteResult { get; set; }
        public List<Guid> StateWriteLogicalDeviceIds { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO core.device_current_states", StringComparison.Ordinal))
            {
                OnStateUpsert?.Invoke();
                var logicalDeviceId = command.Parameters.Cast<DbParameter>()
                    .Single(parameter => parameter.ParameterName == "logical_device_id").Value;
                StateWriteLogicalDeviceIds.Add((Guid)logicalDeviceId!);
                var versions = new DataTable();
                versions.Columns.Add("StateVersion", typeof(long));
                versions.Columns.Add("OldTypedStateJson", typeof(string));
                versions.Rows.Add(StateWriteResult, DBNull.Value);
                return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(versions.CreateDataReader()));
            }

            var ownership = new DataTable();
            ownership.Columns.Add("exists", typeof(bool));
            ownership.Rows.Add(false);
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(ownership.CreateDataReader()));
        }
    }

    private sealed class ConnectionOpenInterceptor : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }
}
