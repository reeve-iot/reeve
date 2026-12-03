using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceDeleteWorkloadTeardownTests
{
    private const string PluginTypeId = "camera-go2rtc";
    private const string WorkloadId = "camera";
    private const string DeleteHolder = "delete-holder";

    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid actorUserId = Guid.NewGuid();
    private readonly Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider updateStartLocks = HeldUpdateStart();

    public PluginInstanceDeleteWorkloadTeardownTests()
    {
        systemClock.UtcNow.Returns(new DateTimeOffset(2026, 9, 8, 12, 53, 50, TimeSpan.Zero));
        pluginInstanceManager.GetHealth(Arg.Any<Guid>())
            .Returns(new PluginHealthReport(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Deleting_an_instance_leaves_its_workload_rows_Terminating()
    {
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(Deleting_an_instance_leaves_its_workload_rows_Terminating),
            lifecycle: db => new TerminatingLifecycle(db));

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Terminating);
        await AssertNoOrphanedWorkloadRowsAsync(dbContext);
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Deleting_an_instance_deletes_the_keys_of_its_plugin_cache_namespace()
    {
        var database = Substitute.For<StackExchange.Redis.IDatabase>();
        database.KeyDeleteAsync(Arg.Any<StackExchange.Redis.RedisKey>(), Arg.Any<StackExchange.Redis.CommandFlags>()).Returns(true);
        var primary = Substitute.For<StackExchange.Redis.IServer>();
        primary.IsConnected.Returns(true);
        var redis = Substitute.For<StackExchange.Redis.IConnectionMultiplexer>();
        redis.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(database);
        redis.GetServers().Returns([primary]);
        var (service, _, instanceId, _) = await ArrangeAsync(
            nameof(Deleting_an_instance_deletes_the_keys_of_its_plugin_cache_namespace),
            lifecycle: db => new TerminatingLifecycle(db),
            cacheJanitor: new PluginInstanceCacheJanitor(redis, NullLogger<PluginInstanceCacheJanitor>.Instance));
        var cacheKey = $"plugin:{instanceId:D}:token";
        primary.KeysAsync(default, default, default, default, default, default)
            .ReturnsForAnyArgs(_ => KeysOf(cacheKey));

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await database.Received(1).KeyDeleteAsync((StackExchange.Redis.RedisKey)cacheKey, Arg.Any<StackExchange.Redis.CommandFlags>());
    }

    [Fact]
    public async Task Deleting_an_instance_removes_it_from_the_alert_delivery_selection()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Deleting_an_instance_removes_it_from_the_alert_delivery_selection),
            lifecycle: db => new TerminatingLifecycle(db));
        var other = Guid.NewGuid();
        var store = new Reeve.Infrastructure.RuntimeSettings.RuntimeSettingsStore(dbContext,
            new Reeve.Infrastructure.RuntimeSettings.RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider),
            new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        await new Reeve.Infrastructure.Alerts.Delivery.AlertDeliverySettings(IssueSeverity.Warning, [other, instanceId]).WriteAsync(store);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var settings = await Reeve.Infrastructure.Alerts.Delivery.AlertDeliverySettings.ReadAsync(dbContext);
        settings.SinkInstanceIds.Should().Equal(other);
    }

    [Fact]
    public async Task A_teardown_that_never_confirms_refuses_the_delete_and_keeps_the_instance()
    {
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_teardown_that_never_confirms_refuses_the_delete_and_keeps_the_instance),
            lifecycle: db => new TerminatingLifecycle(db) { ClobberAlways = true });

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>())
            .Which.WorkloadInstanceIds.Should().Equal(workloadInstanceId);
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
        await AssertNoOrphanedWorkloadRowsAsync(dbContext);
    }

    [Fact]
    public async Task A_refused_delete_never_starts_the_instance_it_stopped_again()
    {
        var (service, _, instanceId, _) = await ArrangeAsync(
            nameof(A_refused_delete_never_starts_the_instance_it_stopped_again),
            lifecycle: db => new TerminatingLifecycle(db) { ClobberAlways = true });

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>();
        await pluginInstanceManager.Received(1).StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_partly_confirmed_teardown_names_the_blocking_rows_and_says_the_rest_go()
    {
        var sparedWorkloadId = Guid.NewGuid();
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_partly_confirmed_teardown_names_the_blocking_rows_and_says_the_rest_go),
            lifecycle: db => new TerminatingLifecycle(db) { ClobberAlways = true, Spared = sparedWorkloadId });
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(sparedWorkloadId, instanceId, "spared"));
        await dbContext.SaveAllAsync();

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>()).Which;
        refusal.WorkloadInstanceIds.Should().Equal(workloadInstanceId);
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
    }

    [Fact]
    public async Task A_teardown_that_fails_half_way_leaves_the_instance_Deleting_instead_of_starting_it()
    {
        var sparedWorkloadId = Guid.NewGuid();
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_teardown_that_fails_half_way_leaves_the_instance_Deleting_instead_of_starting_it),
            lifecycle: db => new TerminatingLifecycle(db) { ClobberAlways = true, Spared = sparedWorkloadId });
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(sparedWorkloadId, instanceId, "spared"));
        await dbContext.SaveAllAsync();

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
    }

    [Fact]
    public async Task A_delete_that_faults_after_its_teardown_leaves_the_row_Deleting_and_a_retry_finishes_it()
    {
        var faulting = true;
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_delete_that_faults_after_its_teardown_leaves_the_row_Deleting_and_a_retry_finishes_it),
            lifecycle: db => new TerminatingLifecycle(db), modelGate: FaultingModelGate(() => faulting));

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>())
            .Which.InnerException.Should().BeOfType<InvalidOperationException>();
        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Terminating);
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).DeletionCause
            .Should().NotBeNullOrEmpty();

        faulting = false;
        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stop_that_fails_leaves_the_row_Deleting_with_its_cause()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_stop_that_fails_leaves_the_row_Deleting_with_its_cause),
            lifecycle: db => new TerminatingLifecycle(db), seedWorkloadRow: false);
        pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("stop failed")));

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).DeletionCause
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_delete_aborted_while_stopping_leaves_the_row_Deleting_and_never_starts_it_again()
    {
        using var request = new CancellationTokenSource();
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_delete_aborted_while_stopping_leaves_the_row_Deleting_and_never_starts_it_again),
            lifecycle: db => new TerminatingLifecycle(db));
        pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                request.Cancel();
                return Task.FromCanceled(request.Token);
            });

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, request.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).DeletionCause
            .Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_meter_written_through_the_guard_once_the_delete_has_marked_the_instance_is_refused_before_the_delete_checks_meters()
    {
        const string testName = nameof(A_meter_written_through_the_guard_once_the_delete_has_marked_the_instance_is_refused_before_the_delete_checks_meters);
        var deviceId = Guid.NewGuid();
        var probe = new MeterWriteAtMeterCheck(testName, deviceId, DeleteHolder);
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            testName, lifecycle: db => new TerminatingLifecycle(db), interceptors: [probe]);
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        probe.Arm();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        probe.Outcome.Should().BeOfType<Reeve.Application.Utility.UtilityMeterSourceBeingDeletedException>();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_meter_refused_delete_clears_its_mark_and_leaves_the_instance_enabled_and_not_Deleting()
    {
        const string testName = nameof(A_meter_refused_delete_clears_its_mark_and_leaves_the_instance_enabled_and_not_Deleting);
        var (service, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: db => new TerminatingLifecycle(db));
        var deviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        dbContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Main meter", UtilityType.Electricity, deviceId, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceFeedsUtilityMetersException>();
        var row = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId);
        row.IsDeleting.Should().BeFalse();
        row.IsEnabled.Should().BeTrue();
        row.DeletionHolder.Should().BeNull();
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enabling_a_row_read_before_the_delete_saved_is_refused_and_the_row_stays_disabled()
    {
        const string testName = nameof(Enabling_a_row_read_before_the_delete_saved_is_refused_and_the_row_stays_disabled);
        var (_, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: null, seedWorkloadRow: false);
        var staleRead = await dbContext.PluginInstances.SingleAsync(pi => pi.Id == instanceId);
        await using (var deleter = TestDbContextFactory.Create(testName, ensureFresh: false))
        {
            await PluginInstanceDeletingRows.MarkDeletingAsync(deleter, instanceId, systemClock.UtcNow);
        }
        var changeLog = Substitute.For<Reeve.Cluster.IChangeLog>();

        var act = () => new PluginInstanceLifecycleWriter(dbContext, changeLog).EnableAsync(staleRead.Id, systemClock.UtcNow, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceDeletingException>();
        await changeLog.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default);
        dbContext.ChangeTracker.Clear();
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
    }

    [Fact]
    public async Task Enabling_a_row_that_is_gone_is_refused_as_not_found()
    {
        var (_, dbContext, _, _) = await ArrangeAsync(nameof(Enabling_a_row_that_is_gone_is_refused_as_not_found), lifecycle: null, seedWorkloadRow: false);
        var writer = new PluginInstanceLifecycleWriter(dbContext, Substitute.For<Reeve.Cluster.IChangeLog>());

        var act = () => writer.EnableAsync(Guid.NewGuid(), systemClock.UtcNow, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task Enabling_and_disabling_a_row_each_append_the_plugin_instance_change_log_entry()
    {
        var (_, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Enabling_and_disabling_a_row_each_append_the_plugin_instance_change_log_entry), lifecycle: null, seedWorkloadRow: false);
        var changeLog = Substitute.For<Reeve.Cluster.IChangeLog>();
        var writer = new PluginInstanceLifecycleWriter(dbContext, changeLog);

        await writer.DisableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).IsEnabled.Should().BeFalse();
        await writer.EnableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).IsEnabled.Should().BeTrue();

        await changeLog.Received(2).AppendAsync(
            Arg.Any<System.Data.Common.DbTransaction>(),
            Arg.Is<IReadOnlyCollection<Reeve.Cluster.ChangeEntry>>(entries =>
                entries.Single().AggregateType == "plugin_instance" && entries.Single().AggregateKey == instanceId.ToString()),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_delete_that_loaded_the_row_disabled_while_an_enable_committed_still_ends_disabled_and_Deleting()
    {
        const string testName = nameof(A_delete_that_loaded_the_row_disabled_while_an_enable_committed_still_ends_disabled_and_Deleting);
        var (_, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: null, seedWorkloadRow: false);
        var changeLog = Substitute.For<Reeve.Cluster.IChangeLog>();
        await new PluginInstanceLifecycleWriter(dbContext, changeLog).DisableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        dbContext.ChangeTracker.Clear();
        var loadedDisabled = await dbContext.PluginInstances.SingleAsync(pi => pi.Id == instanceId);
        loadedDisabled.IsEnabled.Should().BeFalse();
        await using (var enabler = TestDbContextFactory.Create(testName, ensureFresh: false))
        {
            await new PluginInstanceLifecycleWriter(enabler, changeLog).EnableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        }

        await new PluginInstanceLifecycleWriter(dbContext, changeLog)
            .BeginDeletingAsync(instanceId, DeleteHolder, systemClock.UtcNow, CancellationToken.None);

        dbContext.ChangeTracker.Clear();
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
    }

    [Fact]
    public async Task The_oldest_instance_an_update_would_target_skips_a_row_being_deleted()
    {
        const string testName = nameof(The_oldest_instance_an_update_would_target_skips_a_row_being_deleted);
        var (_, dbContext, deletingId, _) = await ArrangeAsync(testName, lifecycle: null, seedWorkloadRow: false);
        await PluginInstanceDeletingRows.MarkDeletingAsync(dbContext, deletingId, systemClock.UtcNow);
        var keptId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(keptId, PluginTypeId, "Newer", true, systemClock.UtcNow.AddHours(1)));
        await dbContext.SaveAllAsync();

        var oldest = await PluginRepositoryService.OldestInstanceAsync(dbContext, PluginTypeId, CancellationToken.None);

        oldest!.Id.Should().Be(keptId);
    }

    [Fact]
    public async Task A_Deleting_instance_refuses_to_be_enabled_updated_or_reloaded()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_Deleting_instance_refuses_to_be_enabled_updated_or_reloaded),
            lifecycle: db => new TerminatingLifecycle(db), seedWorkloadRow: false);
        await PluginInstanceDeletingRows.MarkDeletingAsync(dbContext, instanceId, systemClock.UtcNow);

        await ((Func<Task>)(() => service.SetEnabledAsync(actorUserId, instanceId, true, CancellationToken.None)))
            .Should().ThrowAsync<PluginInstanceDeletingException>();
        await ((Func<Task>)(() => service.UpdateInstanceAsync(actorUserId, instanceId,
                new Reeve.Contracts.UpdatePluginInstanceRequest("Renamed", true, new Dictionary<string, string>()), CancellationToken.None)))
            .Should().ThrowAsync<PluginInstanceDeletingException>();
        await ((Func<Task>)(() => service.ReloadInstanceAsync(actorUserId, instanceId, CancellationToken.None)))
            .Should().ThrowAsync<PluginInstanceDeletingException>();
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
    }

    [Fact]
    public async Task A_request_aborted_during_the_teardown_does_not_split_it_and_the_delete_completes()
    {
        using var request = new CancellationTokenSource();
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_request_aborted_during_the_teardown_does_not_split_it_and_the_delete_completes),
            lifecycle: db => new CancellingLifecycle(request, db));

        await service.DeleteInstanceAsync(actorUserId, instanceId, request.Token);

        request.IsCancellationRequested.Should().BeTrue();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Terminating);
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_request_aborted_after_the_teardown_is_confirmed_still_removes_the_instance()
    {
        using var request = new CancellationTokenSource();
        var modelGate = Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>();
        modelGate.LockForModelChangeAsync(
                Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                request.Cancel();
                return Task.CompletedTask;
            });
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_request_aborted_after_the_teardown_is_confirmed_still_removes_the_instance),
            lifecycle: db => new TerminatingLifecycle(db),
            modelGate: modelGate);

        await service.DeleteInstanceAsync(actorUserId, instanceId, request.Token);

        request.IsCancellationRequested.Should().BeTrue();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Terminating);
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(entry => entry.Action == "plugin.uninstalled" && entry.EntityId == instanceId),
            Arg.Is<CancellationToken>(token => !token.CanBeCanceled));
    }

    [Fact]
    public async Task A_throwing_teardown_refuses_the_delete_and_keeps_the_instance()
    {
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_throwing_teardown_refuses_the_delete_and_keeps_the_instance),
            lifecycle: _ => new ThrowingLifecycle());

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>();
        thrown.Which.WorkloadInstanceIds.Should().Equal(workloadInstanceId);
        thrown.WithInnerException<InvalidOperationException>();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeTrue();
        await AssertNoOrphanedWorkloadRowsAsync(dbContext);
    }

    [Fact]
    public async Task A_throwing_teardown_still_deletes_an_instance_that_owns_no_workload_rows()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_throwing_teardown_still_deletes_an_instance_that_owns_no_workload_rows),
            lifecycle: _ => new ThrowingLifecycle(),
            seedWorkloadRow: false);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_missing_teardown_seam_refuses_the_delete_when_the_instance_owns_workloads()
    {
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_missing_teardown_seam_refuses_the_delete_when_the_instance_owns_workloads),
            lifecycle: null);

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>())
            .Which.WorkloadInstanceIds.Should().Equal(workloadInstanceId);
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeTrue();
    }

    [Fact]
    public async Task An_instance_with_no_workload_rows_is_deleted_without_a_teardown_seam()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(An_instance_with_no_workload_rows_is_deleted_without_a_teardown_seam),
            lifecycle: null,
            seedWorkloadRow: false);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task Another_instances_workload_rows_do_not_block_this_delete()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Another_instances_workload_rows_do_not_block_this_delete),
            lifecycle: null,
            seedWorkloadRow: false);

        var otherInstanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(otherInstanceId, PluginTypeId, "Other", true, systemClock.UtcNow));
        dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(Guid.NewGuid(), otherInstanceId));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_device_that_feeds_a_utility_meter_refuses_the_delete_before_the_workload_is_stopped()
    {
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_device_that_feeds_a_utility_meter_refuses_the_delete_before_the_workload_is_stopped),
            lifecycle: db => new TerminatingLifecycle(db));
        var deviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        var meterId = Guid.NewGuid();
        dbContext.UtilityMeters.Add(new UtilityMeter(meterId, "Main meter", UtilityType.Electricity, deviceId, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstanceFeedsUtilityMetersException>()).Which.MeterNames.Should().Equal("Main meter");
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Healthy);
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeTrue();
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == deviceId)).Should().BeTrue();
        (await dbContext.UtilityMeters.AsNoTracking().AnyAsync(meter => meter.Id == meterId)).Should().BeTrue();
        (await DeletionHolderOfAsync(dbContext, instanceId)).Should().BeNull("a refused delete clears its mark");
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).IsDeleting
            .Should().BeFalse("nothing was torn down, so the instance is not Deleting");
    }

    [Fact]
    public async Task A_meter_created_while_the_instance_stops_refuses_the_delete_as_a_meter_conflict_and_leaves_the_instance_Deleting()
    {
        const string testName = nameof(A_meter_created_while_the_instance_stops_refuses_the_delete_as_a_meter_conflict_and_leaves_the_instance_Deleting);
        var (service, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: db => new TerminatingLifecycle(db));
        var deviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        var meterId = Guid.NewGuid();
        pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var concurrentWriter = TestDbContextFactory.Create(testName, ensureFresh: false);
            concurrentWriter.UtilityMeters.Add(new UtilityMeter(meterId, "Main meter", UtilityType.Electricity, deviceId, "energy", "kWh",
                MeasurementKind.CumulativeCounter, null, null, true, null, systemClock.UtcNow));
            await concurrentWriter.SaveChangesAsync();
        });

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        var meterRefusal = (await act.Should().ThrowAsync<PluginInstanceFeedsUtilityMetersException>()).Which;
        meterRefusal.MeterNames.Should().Equal("Main meter");
        meterRefusal.KeptDisabled.Should().BeTrue();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>());
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == deviceId)).Should().BeTrue();
        (await dbContext.UtilityMeters.AsNoTracking().AnyAsync(meter => meter.Id == meterId)).Should().BeTrue();
    }

    [Fact]
    public async Task A_meter_pointed_at_the_instances_device_while_it_stops_is_refused_and_the_delete_completes()
    {
        const string testName = nameof(A_meter_pointed_at_the_instances_device_while_it_stops_is_refused_and_the_delete_completes);
        var (service, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: db => new TerminatingLifecycle(db));
        var deviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        var slots = Substitute.For<Reeve.Cluster.IClusterSlots>();
        slots.ReadHoldersAsync(PluginRepositoryService.UpdateStartLockKey(PluginTypeId), Arg.Any<CancellationToken>())
            .Returns([new Reeve.Cluster.SlotHolder { Id = DeleteHolder, ReplicaId = "replica-a", Epoch = 1 }]);
        Exception? meterRefusal = null;
        string? holderDuringStop = null;
        pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var concurrentWriter = TestDbContextFactory.Create(testName, ensureFresh: false);
            holderDuringStop = await DeletionHolderOfAsync(concurrentWriter, instanceId);
            var meters = new Reeve.Infrastructure.Utility.UtilityMeterService(concurrentWriter, systemClock,
                TestAccessContexts.Create(concurrentWriter), Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelRevalidator>(),
                new Reeve.Infrastructure.Utility.PluginDeletionMeterSourceGuard(concurrentWriter, new Lazy<Reeve.Cluster.IClusterSlots>(slots)));
            meterRefusal = await Record.ExceptionAsync(() => meters.CreateMeterAsync(Guid.NewGuid(), new Reeve.Contracts.CreateUtilityMeterRequest(
                "Main meter", "Electricity", deviceId, "energy", "kWh", "CumulativeCounter", null, null, true, null)));
        });

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        holderDuringStop.Should().Be(DeleteHolder);
        meterRefusal.Should().BeOfType<Reeve.Application.Utility.UtilityMeterSourceBeingDeletedException>();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == deviceId)).Should().BeFalse();
        (await dbContext.UtilityMeters.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_whose_update_start_mutex_is_lost_is_refused_before_the_stop_and_leaves_the_row_Deleting()
    {
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_delete_whose_update_start_mutex_is_lost_is_refused_before_the_stop_and_leaves_the_row_Deleting),
            lifecycle: db => new TerminatingLifecycle(db));
        var lostMutex = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex>();
        lostMutex.Token.Returns(DeleteHolder);
        lostMutex.Lost.Returns(new CancellationToken(canceled: true));
        updateStartLocks.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(lostMutex);

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Healthy);
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
        (await DeletionHolderOfAsync(dbContext, instanceId)).Should().BeNull();
    }

    [Fact]
    public async Task A_meter_on_a_device_another_plugin_also_feeds_does_not_block_the_delete()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_meter_on_a_device_another_plugin_also_feeds_does_not_block_the_delete),
            lifecycle: db => new TerminatingLifecycle(db));
        var otherInstanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(otherInstanceId, PluginTypeId, "Other", true, systemClock.UtcNow));
        var deviceId = Guid.NewGuid();
        var device = new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(otherInstanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow);
        device.AttachSource(new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow);
        dbContext.LogicalDevices.Add(device);
        dbContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Main meter", UtilityType.Electricity, deviceId, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, systemClock.UtcNow));
        await dbContext.SaveAllAsync();

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(item => item.Id == deviceId)).Should().BeTrue();
    }

    private static async IAsyncEnumerable<StackExchange.Redis.RedisKey> KeysOf(string key)
    {
        await Task.Yield();
        yield return key;
    }

    private async Task<(PluginManagementService Service, ReeveDbContext DbContext, Guid InstanceId, Guid WorkloadInstanceId)> ArrangeAsync(
        string testName,
        Func<ReeveDbContext, IWorkloadLifecycleService>? lifecycle,
        bool seedWorkloadRow = true,
        ReeveDbContext? settingsContext = null,
        Reeve.Application.Devices.ModelChanges.IDeviceModelGate? modelGate = null,
        IEnumerable<IInterceptor>? interceptors = null,
        PluginInstanceCacheJanitor? cacheJanitor = null)
    {
        var dbContext = TestDbContextFactory.Create(testName, interceptors: interceptors);
        var instanceId = Guid.NewGuid();
        var workloadInstanceId = Guid.NewGuid();

        dbContext.PluginInstances.Add(
            new PluginInstance(instanceId, PluginTypeId, "Kamera", true, systemClock.UtcNow));
        if (seedWorkloadRow)
        {
            dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(workloadInstanceId, instanceId));
        }

        await dbContext.SaveAllAsync();

        var service = new PluginManagementService(
            dbContext,
            modelGate ?? NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: null, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            Substitute.For<IPluginAssemblyChangeStore>(),
            auditWriter,
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                settingsContext ?? dbContext, TestDbContextFactory.DataProtectionProvider,
                NullLogger<IntegrationSettingsStore>.Instance),
            authorizationService,
            systemClock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            HostModuleStore.ConsentStore(dbContext),
            HostModuleStore.InstanceRepository(dbContext),
            HostModuleStore.Context(dbContext),
            workloadLifecycle: lifecycle?.Invoke(dbContext),
            replicaIdentity: NSubstitute.Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            distributedLockProvider: updateStartLocks,
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            cacheJanitor: cacheJanitor,
            flows: TestPluginFlows.InProcess(pluginInstanceManager));

        return (service, dbContext, instanceId, workloadInstanceId);
    }

    private static Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider HeldUpdateStart()
    {
        var mutex = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutex>();
        mutex.Token.Returns(DeleteHolder);
        var provider = Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>();
        provider.TryAcquireAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(mutex);
        return provider;
    }

    private static Reeve.Application.Devices.ModelChanges.IDeviceModelGate FaultingModelGate(Func<bool> faulting)
    {
        var modelGate = Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>();
        modelGate.LockForModelChangeAsync(default!, default!, default).ReturnsForAnyArgs<Task>(
            _ => faulting() ? throw new InvalidOperationException("database hiccup") : Task.CompletedTask);
        return modelGate;
    }

    private static async Task AssertDeletingAndDisabledAsync(ReeveDbContext dbContext, Guid instanceId)
    {
        var row = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId);
        row.IsDeleting.Should().BeTrue();
        row.IsEnabled.Should().BeFalse();
    }

    private static Task<string?> DeletionHolderOfAsync(ReeveDbContext dbContext, Guid instanceId) =>
        dbContext.PluginInstances.AsNoTracking().Where(pi => pi.Id == instanceId).Select(pi => pi.DeletionHolder).SingleAsync();

    private static WorkloadInstance HealthyWorkload(Guid workloadInstanceId, Guid pluginInstanceId, string workloadId = WorkloadId)
    {
        var now = DateTimeOffset.UtcNow;
        var workload = WorkloadInstance.Create(workloadInstanceId, pluginInstanceId, PluginTypeId, workloadId, now);
        workload.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now);
        workload.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
        return workload;
    }

    private static async Task<WorkloadInstanceState?> StateOfAsync(ReeveDbContext dbContext, Guid workloadInstanceId)
        => await dbContext.Workloads().WorkloadInstances.AsNoTracking()
            .Where(workload => workload.Id == workloadInstanceId)
            .Select(workload => (WorkloadInstanceState?)workload.State)
            .FirstOrDefaultAsync();

    private static async Task AssertNoOrphanedWorkloadRowsAsync(ReeveDbContext dbContext)
    {
        var owners = await dbContext.PluginInstances.AsNoTracking().Select(pi => pi.Id).ToListAsync();
        var orphans = await dbContext.Workloads().WorkloadInstances.AsNoTracking()
            .Where(workload => !owners.Contains(workload.GroupInstanceId)
                && workload.State != WorkloadInstanceState.Terminating)
            .Select(workload => workload.Id)
            .ToListAsync();

        orphans.Should().BeEmpty(
            "a workload row that is not Terminating and whose plugin instance is gone is reconciled by nobody");
    }

    private sealed class MeterWriteAtMeterCheck(string testName, Guid deviceId, string holder) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int armed;

        public Exception? Outcome { get; private set; }

        public void Arm() => armed = 1;

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("utility_meters", StringComparison.OrdinalIgnoreCase)
                && Interlocked.CompareExchange(ref armed, 0, 1) == 1)
            {
                var slots = Substitute.For<Reeve.Cluster.IClusterSlots>();
                slots.ReadHoldersAsync(PluginRepositoryService.UpdateStartLockKey(PluginTypeId), Arg.Any<CancellationToken>())
                    .Returns([new Reeve.Cluster.SlotHolder { Id = holder, ReplicaId = "replica-a", Epoch = 1 }]);
                await using var concurrentWriter = TestDbContextFactory.Create(testName, ensureFresh: false);
                var guard = new Reeve.Infrastructure.Utility.PluginDeletionMeterSourceGuard(concurrentWriter, new Lazy<Reeve.Cluster.IClusterSlots>(slots));
                try
                {
                    await guard.WriteAsync(deviceId, async () =>
                    {
                        concurrentWriter.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Late meter", UtilityType.Electricity, deviceId, "energy", "kWh",
                            MeasurementKind.CumulativeCounter, null, null, true, null, DateTimeOffset.UtcNow));
                        await concurrentWriter.SaveChangesAsync(cancellationToken);
                    }, cancellationToken);
                }
                catch (Exception exception)
                {
                    Outcome = exception;
                }
            }
            return result;
        }
    }

    private sealed class TerminatingLifecycle(ReeveDbContext dbContext) : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool ClobberAlways { get; init; }

        public Guid? Spared { get; init; }

        public async Task BeginUninstallAsync(
            Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
        {
            var repository = HostModuleStore.InstanceRepository(dbContext);
            foreach (var workload in await repository.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken))
            {
                var now = DateTimeOffset.UtcNow;
                workload.SetRetention(retention, now);
                workload.TransitionTo(
                    WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, "Uninstalled.", now);
                await repository.UpdateAsync(workload, cancellationToken);

                if (!ClobberAlways || workload.Id == Spared)
                {
                    continue;
                }

                await ClobberAsync(workload.Id, cancellationToken);
            }
        }

        private async Task ClobberAsync(Guid workloadInstanceId, CancellationToken cancellationToken)
            => await dbContext.Workloads().WorkloadInstances
                .Where(workload => workload.Id == workloadInstanceId)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(workload => workload.State, WorkloadInstanceState.Degraded)
                        .SetProperty(workload => workload.StateReason, WorkloadStateReason.HealthLost),
                    cancellationToken);

        public Task<WorkloadMaterializeResult> MaterializeAsync(
            WorkloadGroupInstall install, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(
            string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> PinAttachmentAsync(
            Guid workloadInstanceId, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin? pin,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task SetParametersAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class ThrowingLifecycle : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task BeginUninstallAsync(
            Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("workload provider unreachable");

        public Task<WorkloadMaterializeResult> MaterializeAsync(
            WorkloadGroupInstall install, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(
            string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> PinAttachmentAsync(
            Guid workloadInstanceId, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin? pin,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task SetParametersAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class CancellingLifecycle(CancellationTokenSource request, ReeveDbContext dbContext) : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task BeginUninstallAsync(
            Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
        {
            request.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            await new TerminatingLifecycle(dbContext).BeginUninstallAsync(pluginInstanceId, retention, cancellationToken);
        }

        public Task<WorkloadMaterializeResult> MaterializeAsync(
            WorkloadGroupInstall install, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task SuspendAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task ResumeAsync(Guid moduleInstanceId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<WorkloadGroupAdoptOutcome> AdoptGroupAsync(
            string moduleId, string sourceKey, string? installedVersion, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> PinAttachmentAsync(
            Guid workloadInstanceId, Reeve.Workloads.Abstractions.Domain.Network.WorkloadAttachmentPin? pin,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task SetParametersAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> resolvedParameters,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> CompleteTeardownAsync(WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;

        public T Get(string? name) => CurrentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
