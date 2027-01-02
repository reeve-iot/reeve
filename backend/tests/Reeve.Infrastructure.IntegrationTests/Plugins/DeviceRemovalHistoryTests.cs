using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class DeviceRemovalHistoryTests
{
    private const int RowsPerKind = 40;
    private static readonly DateTimeOffset At = new(2026, 9, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Removing_a_plugin_instance_commits_and_the_sweep_then_deletes_its_devices_history()
    {
        var guard = new RemovalGuard();
        var arranged = await ArrangePluginInstanceAsync(nameof(Removing_a_plugin_instance_commits_and_the_sweep_then_deletes_its_devices_history), guard);

        await arranged.Service.DeleteInstanceAsync(Guid.NewGuid(), arranged.InstanceId, CancellationToken.None);

        guard.TrackedHistoryAtRemoval.Should().Be(0, "the removal never loads history into the change tracker");
        (await arranged.DbContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == arranged.DeviceId)).Should().BeFalse();
        (await arranged.DbContext.MergeSuggestions.AsNoTracking().AnyAsync()).Should().BeFalse("the suggestion pointed at the removed device");
        await AssertHistoryAsync(arranged.DbContext, arranged.DeviceId, expected: RowsPerKind, "the removal returned without touching history");

        await SweepToCompletionAsync(arranged.DbContext);

        await AssertHistoryAsync(arranged.DbContext, arranged.DeviceId, expected: 0);
        await AssertHistoryAsync(arranged.DbContext, arranged.OtherDeviceId, expected: RowsPerKind);
    }

    [Fact]
    public async Task Removing_a_plugin_instance_with_many_devices_leaves_every_devices_history_to_the_sweep()
    {
        var guard = new RemovalGuard();
        var arranged = await ArrangePluginInstanceAsync(nameof(Removing_a_plugin_instance_with_many_devices_leaves_every_devices_history_to_the_sweep), guard);
        var more = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var id = Guid.NewGuid();
            more.Add(id);
            LogicalDeviceTestBuilder.AddLogicalDevice(arranged.DbContext, id, $"ext-more-{i}", $"More {i}", "Light", null, DeviceAvailability.Online, At, arranged.InstanceId);
            await arranged.DbContext.SaveChangesAsync();
            await SeedHistoryAsync(arranged.DbContext, id);
        }

        await arranged.Service.DeleteInstanceAsync(Guid.NewGuid(), arranged.InstanceId, CancellationToken.None);
        await SweepToCompletionAsync(arranged.DbContext);

        foreach (var id in more.Append(arranged.DeviceId))
        {
            await AssertHistoryAsync(arranged.DbContext, id, expected: 0);
        }

        await AssertHistoryAsync(arranged.DbContext, arranged.OtherDeviceId, expected: RowsPerKind);
    }

    [Fact]
    public async Task A_failed_plugin_instance_removal_leaves_every_row_in_place()
    {
        var guard = new RemovalGuard();
        var arranged = await ArrangePluginInstanceAsync(nameof(A_failed_plugin_instance_removal_leaves_every_row_in_place), guard);
        arranged.InstanceManager.StopInstanceAsync(arranged.InstanceId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var concurrentWriter = TestDbContextFactory.Create(nameof(A_failed_plugin_instance_removal_leaves_every_row_in_place), ensureFresh: false);
            await MakeRemovalFailInDatabaseAsync(concurrentWriter, arranged.DeviceId);
        });

        var act = async () => await arranged.Service.DeleteInstanceAsync(Guid.NewGuid(), arranged.InstanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>()).WithInnerException<DbUpdateException>();
        (await arranged.DbContext.MergeSuggestions.AsNoTracking().CountAsync()).Should().BeGreaterThan(0, "the suggestion delete rolled back with the failed save");
        await SweepToCompletionAsync(arranged.DbContext);
        await AssertHistoryAsync(arranged.DbContext, arranged.DeviceId, expected: RowsPerKind, "the device is still there, so its history is not an orphan's");
        (await arranged.DbContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == arranged.DeviceId)).Should().BeTrue();
        var instance = await arranged.DbContext.PluginInstances.AsNoTracking().SingleAsync(p => p.Id == arranged.InstanceId);
        instance.IsEnabled.Should().BeFalse();
        instance.DeletingSinceUtc.Should().NotBeNull("a failed delete leaves the instance deleting, to be retried");
        instance.DeletionCause.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_device_removed_by_its_plugin_commits_and_the_sweep_then_deletes_its_history()
    {
        var guard = new RemovalGuard();
        await using var arranged = await ArrangeSinkAsync(nameof(A_device_removed_by_its_plugin_commits_and_the_sweep_then_deletes_its_history), guard);

        arranged.SeedContext.DeviceModelEvents.Add(new DeviceModelEvent(Guid.NewGuid(), arranged.DeviceId, Guid.NewGuid(),
            "capabilities-changed", "Breaking", null, null, "[]", At));
        await arranged.SeedContext.SaveChangesAsync();
        var eventsBefore = await arranged.SeedContext.DeviceModelEvents.AsNoTracking().CountAsync(e => e.DeviceId == arranged.DeviceId);
        eventsBefore.Should().BeGreaterThan(0, "an empty history would make the kept-count assertion pass for any behaviour");
        var jobsBefore = await arranged.SeedContext.DeviceModelJobs.AsNoTracking().CountAsync(j => j.DeviceId == arranged.DeviceId);

        await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);

        guard.TrackedHistoryAtRemoval.Should().Be(0, "the removal never loads history into the change tracker");
        (await arranged.SeedContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == arranged.DeviceId)).Should().BeFalse();
        (await arranged.SeedContext.DeviceModelEvents.AsNoTracking().CountAsync(e => e.DeviceId == arranged.DeviceId))
            .Should().Be(eventsBefore, "removing the last source records no event, and earlier events are kept for their retention");
        (await arranged.SeedContext.DeviceModelJobs.AsNoTracking().CountAsync(j => j.DeviceId == arranged.DeviceId))
            .Should().Be(jobsBefore, "removing the last source queues no job");
        (await arranged.SeedContext.MergeSuggestions.AsNoTracking().AnyAsync()).Should().BeFalse("the suggestion pointed at the removed device");
        await AssertHistoryAsync(arranged.SeedContext, arranged.DeviceId, expected: RowsPerKind, "the removal returned without touching history");

        await SweepToCompletionAsync(arranged.SeedContext);

        await AssertHistoryAsync(arranged.SeedContext, arranged.DeviceId, expected: 0);
        await AssertHistoryAsync(arranged.SeedContext, arranged.OtherDeviceId, expected: RowsPerKind);
    }

    [Fact]
    public async Task A_device_a_utility_meter_reads_from_is_kept_offline_when_its_plugin_removes_it()
    {
        await using var arranged = await ArrangeSinkAsync(
            nameof(A_device_a_utility_meter_reads_from_is_kept_offline_when_its_plugin_removes_it), new RemovalGuard());
        arranged.SeedContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Main meter", UtilityType.Electricity, arranged.DeviceId,
            "energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, At));
        await arranged.SeedContext.SaveChangesAsync();

        var act = async () => await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);

        await act.Should().NotThrowAsync();
        var device = await arranged.SeedContext.LogicalDevices.AsNoTracking().Include(d => d.Sources)
            .SingleAsync(d => d.Id == arranged.DeviceId);
        device.Sources.Should().ContainSingle(source => source.ExternalId == arranged.ExternalId)
            .Which.Health.Should().Be(SourceHealth.Offline);
        device.Availability.Should().Be(DeviceAvailability.Offline);

        await arranged.Sink.DeviceDiscoveredAsync(DiscoveredLock(arranged.ExternalId, "Removed lock"), CancellationToken.None);

        var back = await arranged.SeedContext.LogicalDevices.AsNoTracking().Include(d => d.Sources)
            .SingleAsync(d => d.Sources.Any(source => source.ExternalId == arranged.ExternalId));
        back.Id.Should().Be(arranged.DeviceId, "the plugin's new report lands on the kept device and its source");
        back.Availability.Should().Be(DeviceAvailability.Online);
    }

    [Fact]
    public async Task A_kept_device_asks_the_live_grain_outside_a_transaction_and_a_repeated_report_raises_nothing()
    {
        var events = Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>();
        var open = new SettableConfigView<OpenAlertState>();
        var askedOutsideATransaction = new List<bool>();
        var removing = false;
        await using var arranged = await ArrangeSinkAsync(
            nameof(A_kept_device_asks_the_live_grain_outside_a_transaction_and_a_repeated_report_raises_nothing),
            new RemovalGuard(), services =>
            {
                services.AddSingleton(events);
                services.AddSingleton<IConfigView<OpenAlertState>>(open);
                services.AddScoped(provider =>
                {
                    var db = provider.GetRequiredService<ReeveDbContext>();
                    var fake = new FakeLiveDeviceStates();
                    var states = Substitute.For<ILiveDeviceStates>();
                    states.ReadAsync(Arg.Any<IReadOnlyCollection<AskedDevice>>(), Arg.Any<CancellationToken>()).Returns(call =>
                    {
                        if (removing) askedOutsideATransaction.Add(db.Database.CurrentTransaction is null);
                        return fake.ReadAsync(call.Arg<IReadOnlyCollection<AskedDevice>>(), CancellationToken.None);
                    });
                    return states;
                });
            });
        arranged.SeedContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Main meter", UtilityType.Electricity, arranged.DeviceId,
            "energy", "kWh", MeasurementKind.CumulativeCounter, null, null, true, null, At));
        await arranged.SeedContext.SaveChangesAsync();
        removing = true;
        events.ClearReceivedCalls();

        await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);

        askedOutsideATransaction.Should().Equal(true);
        events.Received(1).Raise(Arg.Any<ReeveDbContext>(), Arg.Is<KeptDeviceChanged>(kept => kept.DeviceId == arranged.DeviceId));

        open.Set(AlertStates.Open([new OpenAlertRef("kept", DeviceKeptForMetersAlerts.Code,
            new Dictionary<string, string> { ["deviceId"] = arranged.DeviceId.ToString("D") }, null)]));
        events.ClearReceivedCalls();

        await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);

        events.DidNotReceive().Raise(Arg.Any<ReeveDbContext>(), Arg.Any<KeptDeviceChanged>());
    }

    [Fact]
    public async Task Removing_one_of_two_sources_records_one_event_and_one_model_change()
    {
        var guard = new RemovalGuard();
        await using var arranged = await ArrangeSinkAsync(nameof(Removing_one_of_two_sources_records_one_event_and_one_model_change), guard);
        var otherInstanceId = Guid.NewGuid();
        arranged.SeedContext.SeedPluginInstance(otherInstanceId);
        arranged.SeedContext.ChangeTracker.Clear();
        var device = await arranged.SeedContext.LogicalDevices.Include(logicalDevice => logicalDevice.Sources)
            .SingleAsync(logicalDevice => logicalDevice.Id == arranged.DeviceId);
        var survivor = new DeviceSource(otherInstanceId, "ext-survivor", "Lock", null, At);
        device.AttachSource(survivor, At);
        arranged.SeedContext.Entry(survivor).State = EntityState.Added;
        await arranged.SeedContext.SaveChangesAsync();
        arranged.SeedContext.ChangeTracker.Clear();

        var eventsBefore = await arranged.SeedContext.DeviceModelEvents.AsNoTracking().CountAsync(modelEvent => modelEvent.DeviceId == arranged.DeviceId);
        var changesBefore = (await Reeve.Infrastructure.IntegrationTests.Devices.ModelChangeRows.OfAsync(arranged.SeedContext, arranged.DeviceId)).Count;

        await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);

        (await arranged.SeedContext.LogicalDevices.AsNoTracking().AnyAsync(logicalDevice => logicalDevice.Id == arranged.DeviceId)).Should().BeTrue();
        var removalEvents = await arranged.SeedContext.DeviceModelEvents.AsNoTracking()
            .Where(modelEvent => modelEvent.DeviceId == arranged.DeviceId && modelEvent.Origin == "source-removed").ToListAsync();
        removalEvents.Should().ContainSingle();
        (await arranged.SeedContext.DeviceModelEvents.AsNoTracking().CountAsync(modelEvent => modelEvent.DeviceId == arranged.DeviceId)).Should().Be(eventsBefore + 1);
        (await Reeve.Infrastructure.IntegrationTests.Devices.ModelChangeRows.OfAsync(arranged.SeedContext, arranged.DeviceId)).Should().HaveCount(changesBefore + 1);
    }

    [Fact]
    public async Task Rows_written_for_a_device_while_it_is_being_removed_are_swept_too()
    {
        var guard = new RemovalGuard();
        await using var arranged = await ArrangeSinkAsync(nameof(Rows_written_for_a_device_while_it_is_being_removed_are_swept_too), guard);
        await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);
        await SweepToCompletionAsync(arranged.SeedContext);

        await SeedHistoryAsync(arranged.SeedContext, arranged.DeviceId);
        await SweepToCompletionAsync(arranged.SeedContext);

        await AssertHistoryAsync(arranged.SeedContext, arranged.DeviceId, expected: 0);
        await AssertHistoryAsync(arranged.SeedContext, arranged.OtherDeviceId, expected: RowsPerKind);
    }

    [Fact]
    public async Task A_failed_device_removal_by_its_plugin_leaves_every_row_in_place()
    {
        var guard = new RemovalGuard();
        await using var arranged = await ArrangeSinkAsync(nameof(A_failed_device_removal_by_its_plugin_leaves_every_row_in_place), guard);
        await MakeRemovalFailInDatabaseAsync(arranged.SeedContext, arranged.DeviceId);

        var act = async () => await arranged.Sink.DeviceRemovedAsync(arranged.ExternalId, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        (await arranged.SeedContext.MergeSuggestions.AsNoTracking().CountAsync()).Should().BeGreaterThan(0, "the suggestion delete rolled back with the failed save");
        await SweepToCompletionAsync(arranged.SeedContext);
        await AssertHistoryAsync(arranged.SeedContext, arranged.DeviceId, expected: RowsPerKind, "the device is still there, so its history is not an orphan's");
        (await arranged.SeedContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == arranged.DeviceId)).Should().BeTrue();
    }

    [Fact]
    public async Task History_is_deleted_with_one_statement_per_table()
    {
        var statements = new DeleteCounter();
        await using var db = TestDbContextFactory.Create(nameof(History_is_deleted_with_one_statement_per_table), interceptors: [statements]);
        var deviceId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await SeedHistoryAsync(db, deviceId);
        await SeedHistoryAsync(db, otherId);
        statements.Reset();

        var deleted = await LogicalDeviceRemoval.DeleteHistoryAsync(db, deviceId, CancellationToken.None);

        deleted.Should().Be(3 * RowsPerKind, "all rows of one device across three tables");
        statements.Count.Should().Be(3, "one statement by device id for each table");
        await AssertHistoryAsync(db, deviceId, expected: 0);
        await AssertHistoryAsync(db, otherId, expected: RowsPerKind);
    }

    [Fact]
    public async Task The_sweep_deletes_history_from_compressed_chunks_without_decompressing_them()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_sweep_deletes_history_from_compressed_chunks_without_decompressing_them));
        var orphanId = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, liveId, "ext-live", "Live", "Light", null, DeviceAvailability.Online, At);
        await db.SaveChangesAsync();
        await SeedHistoryAsync(db, orphanId);
        await SeedHistoryAsync(db, liveId);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT compress_chunk(chunk) FROM show_chunks('telemetry.device_telemetry') AS chunk;");
        var chunks = await TelemetryChunksAsync(db);
        chunks.Total.Should().BeGreaterThan(0);
        chunks.Compressed.Should().Be(chunks.Total, "the precondition: every telemetry row is in a compressed chunk");
        await db.Database.ExecuteSqlRawAsync("SET timescaledb.max_tuples_decompressed_per_dml_transaction = 1;");

        await SweepToCompletionAsync(db);

        await AssertHistoryAsync(db, orphanId, expected: 0);
        await AssertHistoryAsync(db, liveId, expected: RowsPerKind);
    }

    [Fact]
    public async Task Hourly_buckets_are_deleted_in_bounded_batches_until_none_is_left()
    {
        var statements = new DeleteCounter();
        await using var db = TestDbContextFactory.Create(nameof(Hourly_buckets_are_deleted_in_bounded_batches_until_none_is_left), interceptors: [statements]);
        var deviceId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await SeedHistoryAndAggregateAsync(db, deviceId);
        await SeedHistoryAndAggregateAsync(db, otherId);
        var buckets = await AggregateRowsAsync(db, deviceId);
        var otherBuckets = await AggregateRowsAsync(db, otherId);
        buckets.Should().BeGreaterThan(7, "the precondition: more than one batch of buckets");
        statements.Reset();

        var deleted = await LogicalDeviceRemoval.DeleteAggregateRowsAsync(db, deviceId, CancellationToken.None, batchSize: 7);

        deleted.Should().Be(buckets);
        statements.Count.Should().Be((int)(buckets / 7) + 1, "a batch of 7 per statement, and one short batch ends the loop");
        (await AggregateRowsAsync(db, deviceId)).Should().Be(0);
        (await AggregateRowsAsync(db, otherId)).Should().Be(otherBuckets);
    }

    [Fact]
    public async Task History_is_never_deleted_inside_a_transaction()
    {
        await using var db = TestDbContextFactory.Create(nameof(History_is_never_deleted_inside_a_transaction));
        var deviceId = Guid.NewGuid();
        await SeedHistoryAsync(db, deviceId);
        await using var transaction = await db.Database.BeginTransactionAsync();

        var act = async () => await LogicalDeviceRemoval.DeleteHistoryAsync(db, deviceId, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        await AssertHistoryAsync(db, deviceId, expected: RowsPerKind);
    }

    [Fact]
    public async Task The_sweep_deletes_history_of_devices_that_no_longer_exist_and_keeps_the_rest()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_sweep_deletes_history_of_devices_that_no_longer_exist_and_keeps_the_rest));
        var orphanA = Guid.NewGuid();
        var orphanB = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, liveId, "ext-live", "Live", "Light", null, DeviceAvailability.Online, At);
        await db.SaveChangesAsync();
        await SeedHistoryAndAggregateAsync(db, orphanA);
        await SeedHistoryAndAggregateAsync(db, orphanB);
        await SeedHistoryAndAggregateAsync(db, liveId);
        var orphanBuckets = await AggregateRowsAsync(db, orphanA) + await AggregateRowsAsync(db, orphanB);
        var liveBuckets = await AggregateRowsAsync(db, liveId);

        var deleted = await SweepToCompletionAsync(db);

        deleted.Should().Be(2 * 3 * RowsPerKind + orphanBuckets, "every row of two orphans in the three history tables and the aggregate");
        (await AggregateRowsAsync(db, liveId)).Should().Be(liveBuckets);
        await AssertHistoryAsync(db, orphanA, expected: 0);
        await AssertHistoryAsync(db, orphanB, expected: 0);
        await AssertHistoryAsync(db, liveId, expected: RowsPerKind);
    }

    [Fact]
    public async Task A_device_with_no_history_is_removed_and_the_sweep_finds_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_device_with_no_history_is_removed_and_the_sweep_finds_nothing));

        var deleted = await SweepToCompletionAsync(db);

        deleted.Should().Be(0);
    }

    [Fact]
    public async Task The_sweep_finishes_a_cleanup_that_was_cut_short()
    {
        using var cut = new CancellationTokenSource();
        await using var db = TestDbContextFactory.Create(nameof(The_sweep_finishes_a_cleanup_that_was_cut_short),
            interceptors: [new CancelAfterFirstDelete(cut)]);
        var removedId = Guid.NewGuid();
        await SeedHistoryAsync(db, removedId);

        var partial = async () => await LogicalDeviceRemoval.DeleteHistoryAsync(db, removedId, cut.Token);

        await partial.Should().ThrowAsync<OperationCanceledException>();
        (await db.TelemetrySamples.CountAsync(s => s.LogicalDeviceId == removedId)).Should().Be(0);
        (await db.DeviceStateEvents.CountAsync(e => e.LogicalDeviceId == removedId)).Should().Be(RowsPerKind);
        (await db.DeviceEventLogs.CountAsync(e => e.LogicalDeviceId == removedId)).Should().Be(RowsPerKind);

        await SweepToCompletionAsync(db);

        await AssertHistoryAsync(db, removedId, expected: 0);
    }

    [Fact]
    public async Task The_sweep_deletes_hourly_buckets_of_removed_devices_and_keeps_a_live_devices()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_sweep_deletes_hourly_buckets_of_removed_devices_and_keeps_a_live_devices));
        var orphanId = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, liveId, "ext-live", "Live", "Light", null, DeviceAvailability.Online, At);
        await db.SaveChangesAsync();
        await SeedHistoryAndAggregateAsync(db, orphanId);
        await SeedHistoryAndAggregateAsync(db, liveId);
        var orphanBuckets = await AggregateRowsAsync(db, orphanId);
        var liveBuckets = await AggregateRowsAsync(db, liveId);
        orphanBuckets.Should().BeGreaterThan(0, "the precondition: the refresh materialised buckets");

        var deleted = await SweepToCompletionAsync(db);

        deleted.Should().Be(3 * RowsPerKind + orphanBuckets, "the orphan's rows in the three history tables and its buckets");
        (await AggregateRowsAsync(db, orphanId)).Should().Be(0);
        (await AggregateRowsAsync(db, liveId)).Should().Be(liveBuckets);
        await AssertHistoryAsync(db, liveId, expected: RowsPerKind);
    }

    [Fact]
    public async Task The_sweep_deletes_buckets_of_a_removed_device_whose_raw_history_is_already_gone()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_sweep_deletes_buckets_of_a_removed_device_whose_raw_history_is_already_gone));
        var orphanId = Guid.NewGuid();
        await SeedHistoryAndAggregateAsync(db, orphanId);
        var buckets = await AggregateRowsAsync(db, orphanId);
        buckets.Should().BeGreaterThan(0, "the precondition: the refresh materialised buckets");
        await DeleteRawHistoryAsync(db, orphanId);

        (await LogicalDeviceRemoval.FindOrphansAsync(db, CancellationToken.None)).Should().Contain(orphanId);
        var deleted = await SweepToCompletionAsync(db);

        deleted.Should().Be(buckets, "only buckets were left to delete");
        (await AggregateRowsAsync(db, orphanId)).Should().Be(0);
    }

    [Fact]
    public async Task A_removed_device_with_only_event_log_rows_is_found_and_swept()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_removed_device_with_only_event_log_rows_is_found_and_swept));
        var orphanId = Guid.NewGuid();
        await SeedHistoryAsync(db, orphanId, telemetry: false, stateEvents: false);

        (await LogicalDeviceRemoval.FindOrphansAsync(db, CancellationToken.None)).Should().Contain(orphanId);
        var deleted = await SweepToCompletionAsync(db);

        deleted.Should().Be(RowsPerKind);
        (await db.DeviceEventLogs.AsNoTracking().CountAsync(e => e.LogicalDeviceId == orphanId)).Should().Be(0);
    }

    [Fact]
    public async Task Deleting_a_removed_devices_history_a_second_time_deletes_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(Deleting_a_removed_devices_history_a_second_time_deletes_nothing));
        var orphanId = Guid.NewGuid();
        await SeedHistoryAndAggregateAsync(db, orphanId);
        var buckets = await AggregateRowsAsync(db, orphanId);
        var store = new DeviceHistoryStore(db);

        var first = await store.DeleteHistoryAsync(orphanId, CancellationToken.None);
        var second = await store.DeleteHistoryAsync(orphanId, CancellationToken.None);

        first.Should().Be(3 * RowsPerKind + buckets, "every raw row of the three tables and every bucket, counted once");
        second.Should().Be(0);
        (await AggregateRowsAsync(db, orphanId)).Should().Be(0);
    }

    [Fact]
    public async Task A_full_aggregate_refresh_after_the_sweep_does_not_bring_back_a_removed_devices_buckets()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_full_aggregate_refresh_after_the_sweep_does_not_bring_back_a_removed_devices_buckets));
        var orphanId = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(db, liveId, "ext-live", "Live", "Light", null, DeviceAvailability.Online, At);
        await db.SaveChangesAsync();
        await SeedHistoryAndAggregateAsync(db, orphanId);
        await SeedHistoryAndAggregateAsync(db, liveId);
        var liveBuckets = await AggregateRowsAsync(db, liveId);

        await SweepToCompletionAsync(db);
        await RefreshAggregateAsync(db);

        (await AggregateRowsAsync(db, orphanId)).Should().Be(0, "the raw rows are gone, so the refresh recomputes nothing for it");
        (await AggregateRowsAsync(db, liveId)).Should().Be(liveBuckets);
    }

    [Fact]
    public async Task The_sweep_deletes_buckets_a_refresh_rebuilt_after_a_cut_short_pass()
    {
        using var cut = new CancellationTokenSource();
        await using var db = TestDbContextFactory.Create(nameof(The_sweep_deletes_buckets_a_refresh_rebuilt_after_a_cut_short_pass),
            interceptors: [new CancelAfterFirstDelete(cut)]);
        var orphanId = Guid.NewGuid();
        await SeedHistoryAndAggregateAsync(db, orphanId);
        var partial = async () => await LogicalDeviceRemoval.DeleteHistoryAsync(db, orphanId, cut.Token);
        await partial.Should().ThrowAsync<OperationCanceledException>();
        await LogicalDeviceRemoval.DeleteAggregateRowsAsync(db, orphanId, CancellationToken.None);
        db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), orphanId, DateTimeOffset.UtcNow.AddDays(-2 * RowsPerKind), "temperature", 1, null, null, "C", null));
        db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), orphanId, DateTimeOffset.UtcNow.AddHours(-2), "temperature", 1, null, null, "C", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await RefreshAggregateAsync(db);
        (await AggregateRowsAsync(db, orphanId)).Should().BeGreaterThan(0, "the precondition: the refresh rebuilt buckets from raw rows");

        await SweepToCompletionAsync(db);

        (await AggregateRowsAsync(db, orphanId)).Should().Be(0, "the pass that deletes the last raw row deletes the buckets after it");
        await AssertHistoryAsync(db, orphanId, expected: 0);
    }

    private static async Task SeedHistoryAndAggregateAsync(ReeveDbContext db, Guid deviceId)
    {
        await SeedHistoryAsync(db, deviceId);
        await RefreshAggregateAsync(db);
    }

    private static Task RefreshAggregateAsync(ReeveDbContext db) =>
        db.Database.ExecuteSqlRawAsync("CALL refresh_continuous_aggregate('telemetry.device_telemetry_hourly', NULL, NULL)");

    private static Task<long> AggregateRowsAsync(ReeveDbContext db, Guid deviceId) =>
        db.Database.SqlQueryRaw<long>(
            "SELECT count(*) AS \"Value\" FROM telemetry.device_telemetry_hourly WHERE logical_device_id = {0}", deviceId).SingleAsync();

    private static async Task DeleteRawHistoryAsync(ReeveDbContext db, Guid deviceId)
    {
        await db.TelemetrySamples.Where(s => s.LogicalDeviceId == deviceId).ExecuteDeleteAsync();
        await db.DeviceStateEvents.Where(e => e.LogicalDeviceId == deviceId).ExecuteDeleteAsync();
        await db.DeviceEventLogs.Where(e => e.LogicalDeviceId == deviceId).ExecuteDeleteAsync();
    }

    private static async Task<(long Total, long Compressed)> TelemetryChunksAsync(ReeveDbContext db)
    {
        const string chunks = "SELECT count(*) AS \"Value\" FROM timescaledb_information.chunks " +
            "WHERE hypertable_schema = 'telemetry' AND hypertable_name = 'device_telemetry'";
        var total = await db.Database.SqlQueryRaw<long>(chunks).SingleAsync();
        var compressed = await db.Database.SqlQueryRaw<long>(chunks + " AND is_compressed").SingleAsync();
        return (total, compressed);
    }

    private static async Task<long> SweepToCompletionAsync(ReeveDbContext db)
    {
        var store = new CountingHistoryStore(new DeviceHistoryStore(db));
        var sweep = new DeviceHistoryOrphansStep(store, NullLogger<DeviceHistoryOrphansStep>.Instance);
        while (await sweep.RunAsync(CancellationToken.None) is StepOutcome.MoreToDo)
        {
        }

        return store.Deleted;
    }

    private static async Task MakeRemovalFailInDatabaseAsync(ReeveDbContext db, Guid deviceId)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE FUNCTION core.refuse_device_delete_for_test() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'the test refuses deleting this device'; END $$;
            """);
        var trigger = $"""
            CREATE TRIGGER refuse_device_delete_for_test BEFORE DELETE ON core.logical_devices
            FOR EACH ROW WHEN (OLD."Id" = '{deviceId}'::uuid) EXECUTE FUNCTION core.refuse_device_delete_for_test();
            """;
        await db.Database.ExecuteSqlRawAsync(trigger);
        db.ChangeTracker.Clear();
    }

    private static async Task AssertHistoryAsync(ReeveDbContext db, Guid deviceId, int expected, string because = "")
    {
        (await db.TelemetrySamples.AsNoTracking().CountAsync(s => s.LogicalDeviceId == deviceId)).Should().Be(expected, because);
        (await db.DeviceStateEvents.AsNoTracking().CountAsync(e => e.LogicalDeviceId == deviceId)).Should().Be(expected, because);
        (await db.DeviceEventLogs.AsNoTracking().CountAsync(e => e.LogicalDeviceId == deviceId)).Should().Be(expected, because);
    }

    private static async Task SeedHistoryAsync(ReeveDbContext db, Guid deviceId, bool telemetry = true, bool stateEvents = true, bool eventLogs = true)
    {
        var newest = DateTimeOffset.UtcNow.AddHours(-1);
        for (var i = 0; i < RowsPerKind; i++)
        {
            if (telemetry) db.TelemetrySamples.Add(new TelemetrySample(Guid.NewGuid(), deviceId, newest.AddDays(-2 * i), "temperature", i, null, null, "C", null));
            if (stateEvents) db.DeviceStateEvents.Add(new DeviceStateEvent(Guid.NewGuid(), deviceId, newest.AddDays(-2 * i), "state", "OFF", "ON", "test"));
            if (eventLogs) db.DeviceEventLogs.Add(new DeviceEventLog(Guid.NewGuid(), deviceId, newest.AddDays(-2 * i), "button_press", null, null, null, null));
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task SeedMergeSuggestionAsync(ReeveDbContext db, Guid left, Guid right)
    {
        if (!await db.MergeSuggestions.AnyAsync())
        {
            db.MergeSuggestions.Add(new MergeSuggestion(left, right, MergeMatchKind.Ieee, "00:11", At));
            await db.SaveChangesAsync();
        }

        db.ChangeTracker.Clear();
    }

    private static async Task<(PluginManagementService Service, ReeveDbContext DbContext, IPluginInstanceManager InstanceManager, Guid InstanceId, Guid DeviceId, Guid OtherDeviceId)>
        ArrangePluginInstanceAsync(string testName, RemovalGuard guard)
    {
        var dbContext = TestDbContextFactory.Create(testName, interceptors: [guard]);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        var instanceId = Guid.NewGuid();
        var otherInstanceId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, deviceId, "ext-removed", "Removed", "Light", null, DeviceAvailability.Online, At, instanceId);
        LogicalDeviceTestBuilder.AddLogicalDevice(dbContext, otherDeviceId, "ext-kept", "Kept", "Light", null, DeviceAvailability.Online, At, otherInstanceId);
        await dbContext.SaveChangesAsync();
        await SeedHistoryAsync(dbContext, deviceId);
        await SeedHistoryAsync(dbContext, otherDeviceId);
        await SeedMergeSuggestionAsync(dbContext, deviceId, otherDeviceId);

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        var service = new PluginManagementService(
            dbContext,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: null),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            instanceManager,
            Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>(),
            Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(dbContext, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            HostModuleStore.ConsentStore(dbContext),
            HostModuleStore.InstanceRepository(dbContext),
            HostModuleStore.Context(dbContext),
            replicaIdentity: Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null, workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), businessEvents: NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            pluginTypes: Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: TestPluginFlows.InProcess(instanceManager), switches: new RecordingSourceSwitches(), oauthTokenStore: TestPluginSignIn.Tokens(), reauthAlert: TestPluginSignIn.Alert(), workloadWrites: new Reeve.Infrastructure.IntegrationTests.Workloads.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
        guard.Armed = true;
        return (service, dbContext, instanceManager, instanceId, deviceId, otherDeviceId);
    }

    private static async Task<SinkHarness> ArrangeSinkAsync(string testName, RemovalGuard guard,
        Action<IServiceCollection>? configure = null)
    {
        var seed = TestDbContextFactory.Create(testName);
        var clock = new TestClock(At);
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddDbContext<ReeveDbContext>((sp, options) => options
            .WithIngestViewCaching(sp)
            .UseReeveDatabase(TestDbContextFactory.ConnectionStringForTestDatabase(testName))
            .AddInterceptors(guard));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
        services.AddSingleton<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(new Reeve.Infrastructure.IntegrationTests.Devices.ModelChangeRows());
        services.AddSingleton<TelemetryLastValues>();
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();

        var instanceId = Guid.NewGuid();
        seed.SeedPluginInstance(instanceId);
        var sink = new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            clock,
            NullLogger<InfrastructureDeviceEventSink>.Instance,
            pluginTypeId: null);

        var externalId = $"0xrem-{Guid.NewGuid():N}";
        var otherExternalId = $"0xkeep-{Guid.NewGuid():N}";
        await sink.DeviceDiscoveredAsync(DiscoveredLock(externalId, "Removed lock"), CancellationToken.None);
        await sink.DeviceDiscoveredAsync(DiscoveredLock(otherExternalId, "Kept lock"), CancellationToken.None);
        var devices = await seed.LogicalDevices.AsNoTracking().Include(d => d.Sources).ToListAsync();
        var deviceId = devices.Single(d => d.Sources.Any(s => s.ExternalId == externalId)).Id;
        var otherDeviceId = devices.Single(d => d.Sources.Any(s => s.ExternalId == otherExternalId)).Id;
        await SeedHistoryAsync(seed, deviceId);
        await SeedHistoryAsync(seed, otherDeviceId);
        await SeedMergeSuggestionAsync(seed, deviceId, otherDeviceId);
        guard.Armed = true;
        return new SinkHarness(provider, seed, sink, externalId, deviceId, otherDeviceId);
    }

    private static DiscoveredLockDevice DiscoveredLock(string externalId, string friendlyName) =>
        new(externalId, friendlyName, null,
            new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true,
                new[] { LockStateTokens.Locked, LockStateTokens.Unlocked, LockStateTokens.Jammed }));

    private sealed class SinkHarness(
        ServiceProvider provider, ReeveDbContext seedContext, InfrastructureDeviceEventSink sink,
        string externalId, Guid deviceId, Guid otherDeviceId) : IAsyncDisposable
    {
        public ReeveDbContext SeedContext { get; } = seedContext;

        public InfrastructureDeviceEventSink Sink { get; } = sink;

        public string ExternalId { get; } = externalId;

        public Guid DeviceId { get; } = deviceId;

        public Guid OtherDeviceId { get; } = otherDeviceId;

        public async ValueTask DisposeAsync()
        {
            await Sink.DisposeAsync();
            await provider.DisposeAsync();
            await SeedContext.DisposeAsync();
        }
    }

    private sealed class CountingHistoryStore(IDeviceHistoryStore inner) : IDeviceHistoryStore
    {
        public long Deleted { get; private set; }

        public Task<IReadOnlyList<Guid>> FindOrphansAsync(CancellationToken cancellationToken) => inner.FindOrphansAsync(cancellationToken);

        public async Task<long> DeleteHistoryAsync(Guid logicalDeviceId, CancellationToken cancellationToken)
        {
            var deleted = await inner.DeleteHistoryAsync(logicalDeviceId, cancellationToken);
            Deleted += deleted;
            return deleted;
        }
    }

    private sealed class DeleteCounter : DbCommandInterceptor
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public void Reset() => Interlocked.Exchange(ref count, 0);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref count);
            }

            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class CancelAfterFirstDelete(CancellationTokenSource source) : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                source.Cancel();
            }

            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class RemovalGuard : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public int TrackedHistoryAtRemoval { get; private set; } = -1;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var entries = eventData.Context!.ChangeTracker.Entries().ToList();
            if (Armed && entries.Any(e => e.Entity is LogicalDevice && e.State == EntityState.Deleted))
            {
                TrackedHistoryAtRemoval = entries.Count(e => e.Entity is TelemetrySample or DeviceStateEvent);
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
