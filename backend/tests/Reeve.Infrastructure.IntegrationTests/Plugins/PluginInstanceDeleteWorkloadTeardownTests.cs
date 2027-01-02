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
using Reeve.Application.Generations;
using Reeve.Application.Plugins;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.IntegrationTests.BusinessEvents;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.IntegrationTests.Changes;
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

    private readonly IAuthorizationService authorizationService = Substitute.For<IAuthorizationService>();
    private readonly IPluginInstanceManager pluginInstanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly ISystemClock systemClock = Substitute.For<ISystemClock>();
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid actorUserId = Guid.NewGuid();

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
    public async Task Deleting_an_instance_removes_its_plugin_cache_entries_and_no_others()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Deleting_an_instance_removes_its_plugin_cache_entries_and_no_others),
            lifecycle: db => new TerminatingLifecycle(db));
        var scopes = ScopeFactoryForTests.Handing(dbContext);
        var other = Guid.NewGuid();
        await new PluginDistributedCache(scopes, new PluginCacheExpiry(TimeProvider.System), instanceId).SetAsync("token", "v", null, CancellationToken.None);
        await new PluginDistributedCache(scopes, new PluginCacheExpiry(TimeProvider.System), other).SetAsync("token", "v", null, CancellationToken.None);

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        (await dbContext.PluginCacheEntries.AsNoTracking().Select(entry => entry.InstanceId).ToListAsync()).Should().Equal(other);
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

        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, instanceId);
        var settings = await Reeve.Infrastructure.Alerts.Delivery.AlertDeliverySettings.ReadAsync(dbContext);
        settings.SinkInstanceIds.Should().Equal(other);
    }

    [Theory]
    [InlineData(false, "Released", "released")]
    [InlineData(true, "Failed", "failed")]
    public async Task A_running_plugin_is_told_of_the_delete_while_its_row_is_enabled_and_is_deleted_whatever_it_answers(bool fails, string outcome, string answered)
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_running_plugin_is_told_of_the_delete_while_its_row_is_enabled_and_is_deleted_whatever_it_answers) + fails,
            lifecycle: db => new TerminatingLifecycle(db));
        bool? enabledWhenTold = null;
        var stopsBefore = -1;
        RunningPlugin(instanceId, async () =>
        {
            enabledWhenTold = (await dbContext.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == instanceId)).IsEnabled;
            stopsBefore = Stops();
            if (fails) throw new InvalidOperationException("the vendor refused");
        });

        var answer = await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        answer.Release.Should().Be(answered);
        enabledWhenTold.Should().BeTrue();
        stopsBefore.Should().Be(0, "the plugin still runs when it is told");
        Stops().Should().Be(1);
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId)).Should().BeFalse();
        RemovalOutcomes().Should().Equal($"{{\"outcome\":\"{outcome}\"}}");
    }

    [Fact]
    public async Task A_disabled_plugin_is_deleted_without_being_told_and_the_audit_says_so()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_disabled_plugin_is_deleted_without_being_told_and_the_audit_says_so),
            lifecycle: db => new TerminatingLifecycle(db), enabled: false);
        var handler = RunningPlugin(instanceId, () => Task.CompletedTask);

        var notice = await service.GetInstanceRemovalNoticeAsync(actorUserId, instanceId, CancellationToken.None);
        var answer = await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        answer.Release.Should().Be("not-running");
        notice.PluginNotRunning.Should().BeTrue();
        await handler.DidNotReceiveWithAnyArgs().OnInstanceRemovingAsync(default);
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId)).Should().BeFalse();
        RemovalOutcomes().Should().Equal("{\"outcome\":\"NotRunning\"}");
    }

    [Fact]
    public async Task A_delete_a_utility_meter_refuses_does_not_tell_the_plugin()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_delete_a_utility_meter_refuses_does_not_tell_the_plugin),
            lifecycle: db => new TerminatingLifecycle(db));
        await CreateMeterAsync(dbContext, await SeedMeteredDeviceAsync(dbContext, instanceId));
        var handler = RunningPlugin(instanceId, () => Task.CompletedTask);

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceFeedsUtilityMetersException>();
        await handler.DidNotReceiveWithAnyArgs().OnInstanceRemovingAsync(default);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == instanceId)).IsEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task A_delete_that_fails_after_the_plugin_was_told_can_be_repeated_at_once()
    {
        var writer = Substitute.For<IPluginInstanceLifecycleWriter>();
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_delete_that_fails_after_the_plugin_was_told_can_be_repeated_at_once),
            lifecycle: db => new TerminatingLifecycle(db), lifecycleWriter: writer);
        var real = new PluginInstanceLifecycleWriter(dbContext);
        writer.BeginReleasingAsync(default, default, default, default).ReturnsForAnyArgs(call =>
            real.BeginReleasingAsync(call.ArgAt<Guid>(0), call.ArgAt<DateTimeOffset>(1), call.ArgAt<DateTimeOffset>(2), CancellationToken.None));
        writer.RecordDeletionCauseAsync(default, default!, default, default).ReturnsForAnyArgs(call =>
            real.RecordDeletionCauseAsync(call.ArgAt<Guid>(0), call.ArgAt<string>(1), call.ArgAt<DateTimeOffset>(2), CancellationToken.None));
        var faulting = true;
        writer.BeginDeletingAsync(default, default, default).ReturnsForAnyArgs(call => faulting
            ? Task.FromException<bool>(new InvalidOperationException("database hiccup"))
            : real.BeginDeletingAsync(call.ArgAt<Guid>(0), call.ArgAt<DateTimeOffset>(1), CancellationToken.None));
        RunningPlugin(instanceId, () => Task.CompletedTask);

        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();
        var row = await dbContext.PluginInstances.AsNoTracking().SingleAsync(candidate => candidate.Id == instanceId);
        row.IsDeleting.Should().BeTrue();
        row.DeletionCause.Should().Contain("database hiccup");
        Stops().Should().Be(0);

        faulting = false;
        (await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None)).Release.Should().Be("released");
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(candidate => candidate.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_whose_replica_died_while_the_plugin_released_is_refused_at_first_and_finished_by_a_later_one()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_delete_whose_replica_died_while_the_plugin_released_is_refused_at_first_and_finished_by_a_later_one),
            lifecycle: db => new TerminatingLifecycle(db));
        var handler = RunningPlugin(instanceId, () => Task.CompletedTask);
        var died = systemClock.UtcNow;
        (await new PluginInstanceLifecycleWriter(dbContext).BeginReleasingAsync(instanceId, died, died, CancellationToken.None)).Should().BeTrue();
        dbContext.ChangeTracker.Clear();
        var delete = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        systemClock.UtcNow.Returns(died + PluginManagementService.ReleaseClaimSpan);
        await delete.Should().ThrowAsync<PluginInstanceDeleteRunningException>();
        await handler.DidNotReceiveWithAnyArgs().OnInstanceRemovingAsync(default);
        systemClock.UtcNow.Returns(died + PluginManagementService.ReleaseClaimSpan + TimeSpan.FromSeconds(1));
        var finished = await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        finished.Release.Should().Be("released");
        await handler.ReceivedWithAnyArgs(1).OnInstanceRemovingAsync(default);
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task Disabling_an_instance_while_its_plugin_releases_is_refused()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Disabling_an_instance_while_its_plugin_releases_is_refused), lifecycle: db => new TerminatingLifecycle(db));
        var writer = new PluginInstanceLifecycleWriter(dbContext);
        (await writer.BeginReleasingAsync(instanceId, systemClock.UtcNow, systemClock.UtcNow, CancellationToken.None)).Should().BeTrue();
        dbContext.ChangeTracker.Clear();

        var asked = () => service.SetEnabledAsync(actorUserId, instanceId, false, CancellationToken.None);
        var written = () => writer.DisableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);

        await asked.Should().ThrowAsync<PluginInstanceDeletingException>();
        await written.Should().ThrowAsync<PluginInstanceDeletingException>();
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == instanceId)).IsEnabled.Should().BeTrue();
        Stops().Should().Be(0);
    }

    [Fact]
    public async Task A_caller_that_leaves_while_the_plugin_releases_does_not_leave_the_instance_enabled()
    {
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(A_caller_that_leaves_while_the_plugin_releases_does_not_leave_the_instance_enabled),
            lifecycle: db => new TerminatingLifecycle(db));
        using var caller = new CancellationTokenSource();
        RunningPlugin(instanceId, () => caller.CancelAsync());

        await service.DeleteInstanceAsync(actorUserId, instanceId, caller.Token);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId)).Should().BeFalse();
    }

    [Fact]
    public async Task Repeating_an_unfinished_delete_does_not_tell_the_plugin_again()
    {
        var faulting = true;
        var (service, _, instanceId, _) = await ArrangeAsync(
            nameof(Repeating_an_unfinished_delete_does_not_tell_the_plugin_again),
            lifecycle: db => new TerminatingLifecycle(db), interceptors: [new AtInstanceRemoval(() => Fault(faulting))]);
        var handler = RunningPlugin(instanceId, () => Task.CompletedTask);
        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        await act.Should().ThrowAsync<PluginInstanceDeleteUnfinishedException>();

        var notice = await service.GetInstanceRemovalNoticeAsync(actorUserId, instanceId, CancellationToken.None);
        faulting = false;
        await act();

        notice.PluginNotRunning.Should().BeFalse("the first delete already told it");
        await handler.ReceivedWithAnyArgs(1).OnInstanceRemovingAsync(default);
        RemovalOutcomes().Should().Equal("{\"outcome\":\"Released\"}");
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
    public async Task Repeating_a_delete_whose_teardown_was_not_confirmed_finishes_it_and_the_devices_follow()
    {
        TerminatingLifecycle? teardown = null;
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Repeating_a_delete_whose_teardown_was_not_confirmed_finishes_it_and_the_devices_follow),
            lifecycle: db => teardown = new TerminatingLifecycle(db) { Unreachable = true });
        var deviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "Camera", "Porch",
            null, new DeviceSource(instanceId, "porch", "Camera", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        var act = async () => await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        await act.Should().ThrowAsync<PluginWorkloadTeardownNotConfirmedException>();
        teardown!.Unreachable = false;

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, instanceId);

        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId)).Should().BeFalse();
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == deviceId)).Should().BeFalse();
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
            lifecycle: db => new TerminatingLifecycle(db), interceptors: [new AtInstanceRemoval(() => Fault(faulting))]);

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
    public async Task A_request_aborted_while_the_instance_stops_still_removes_it()
    {
        using var request = new CancellationTokenSource();
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_request_aborted_while_the_instance_stops_still_removes_it),
            lifecycle: db => new TerminatingLifecycle(db));
        pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                request.Cancel();
                var token = call.Arg<CancellationToken>();
                return token.IsCancellationRequested ? Task.FromCanceled(token) : Task.CompletedTask;
            });

        await service.DeleteInstanceAsync(actorUserId, instanceId, request.Token);

        request.IsCancellationRequested.Should().BeTrue();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        (await StateOfAsync(dbContext, workloadInstanceId)).Should().Be(WorkloadInstanceState.Terminating);
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_meter_created_while_the_delete_holds_the_instance_row_is_refused_and_the_delete_completes()
    {
        const string testName = nameof(A_meter_created_while_the_delete_holds_the_instance_row_is_refused_and_the_delete_completes);
        var paused = new PausedAtMeterCheck();
        var (service, dbContext, instanceId, _) = await ArrangeAsync(
            testName, lifecycle: db => new TerminatingLifecycle(db), interceptors: [paused]);
        var deviceId = await SeedMeteredDeviceAsync(dbContext, instanceId);
        await using var meterContext = TestDbContextFactory.Create(testName, ensureFresh: false);
        Task? create = null;
        paused.Arm(async () =>
        {
            create = CreateMeterAsync(meterContext, deviceId);
            await Utility.MeterSourceWriteGuardTests.UntilWaitingOnALockAsync(meterContext, create);
        });

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        await create!.Awaiting(task => task.WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().ThrowAsync<Reeve.Application.Utility.UtilityMeterSourceBeingDeletedException>();
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        (await dbContext.UtilityMeters.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_delete_started_while_a_new_meter_holds_the_instance_row_is_refused_and_the_meter_stays()
    {
        const string testName = nameof(A_delete_started_while_a_new_meter_holds_the_instance_row_is_refused_and_the_meter_stays);
        var (service, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: db => new TerminatingLifecycle(db));
        var deviceId = await SeedMeteredDeviceAsync(dbContext, instanceId);
        var paused = new PausedAfterMeterInsert();
        await using var meterContext = TestDbContextFactory.Create(testName, ensureFresh: false, interceptors: [paused]);
        await using var observer = TestDbContextFactory.Create(testName, ensureFresh: false);
        var create = CreateMeterAsync(meterContext, deviceId);
        await paused.Inserted.WaitAsync(TimeSpan.FromSeconds(30));

        var delete = service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);
        await Utility.MeterSourceWriteGuardTests.UntilWaitingOnALockAsync(observer, delete);
        paused.Release();
        await create.WaitAsync(TimeSpan.FromSeconds(30));

        await delete.Awaiting(task => task.WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().ThrowAsync<PluginInstanceFeedsUtilityMetersException>();
        var row = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId);
        row.IsDeleting.Should().BeFalse("the refusal rolled the start of the delete back");
        row.IsEnabled.Should().BeTrue();
        (await dbContext.UtilityMeters.AsNoTracking().SingleAsync()).SourceDeviceId.Should().Be(deviceId);
        await pluginInstanceManager.DidNotReceive().StopInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_meter_refused_delete_leaves_the_instance_enabled_and_not_Deleting()
    {
        const string testName = nameof(A_meter_refused_delete_leaves_the_instance_enabled_and_not_Deleting);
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

        var act = () => new PluginInstanceLifecycleWriter(dbContext).EnableAsync(staleRead.Id, systemClock.UtcNow, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceDeletingException>();
        dbContext.ChangeTracker.Clear();
        await AssertDeletingAndDisabledAsync(dbContext, instanceId);
    }

    [Fact]
    public async Task Enabling_a_row_that_is_gone_is_refused_as_not_found()
    {
        var (_, dbContext, _, _) = await ArrangeAsync(nameof(Enabling_a_row_that_is_gone_is_refused_as_not_found), lifecycle: null, seedWorkloadRow: false);
        var writer = new PluginInstanceLifecycleWriter(dbContext);

        var act = () => writer.EnableAsync(Guid.NewGuid(), systemClock.UtcNow, CancellationToken.None);

        await act.Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task Enabling_and_disabling_a_row_each_announce_the_plugins()
    {
        var changes = Substitute.For<IChangeChannel>();
        var (_, dbContext, instanceId, _) = await ArrangeAsync(
            nameof(Enabling_and_disabling_a_row_each_announce_the_plugins), lifecycle: null, seedWorkloadRow: false,
            changes: changes);
        changes.ClearReceivedCalls();
        var writer = new PluginInstanceLifecycleWriter(dbContext);

        await writer.DisableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).IsEnabled.Should().BeFalse();
        await writer.EnableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).IsEnabled.Should().BeTrue();

        await changes.Received(2).PublishAsync(Arg.Is<ChangeSet>(set => set.Groups.Contains(ConfigGroup.Plugins)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_delete_that_loaded_the_row_disabled_while_an_enable_committed_still_ends_disabled_and_Deleting()
    {
        const string testName = nameof(A_delete_that_loaded_the_row_disabled_while_an_enable_committed_still_ends_disabled_and_Deleting);
        var (_, dbContext, instanceId, _) = await ArrangeAsync(testName, lifecycle: null, seedWorkloadRow: false);
        await new PluginInstanceLifecycleWriter(dbContext).DisableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        dbContext.ChangeTracker.Clear();
        var loadedDisabled = await dbContext.PluginInstances.SingleAsync(pi => pi.Id == instanceId);
        loadedDisabled.IsEnabled.Should().BeFalse();
        await using (var enabler = TestDbContextFactory.Create(testName, ensureFresh: false))
        {
            await new PluginInstanceLifecycleWriter(enabler).EnableAsync(instanceId, systemClock.UtcNow, CancellationToken.None);
        }

        await new PluginInstanceLifecycleWriter(dbContext)
            .BeginDeletingAsync(instanceId, systemClock.UtcNow, CancellationToken.None);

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

        var oldest = await PluginInstanceQueries.OldestInstanceAsync(dbContext, PluginTypeId, CancellationToken.None);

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
        var (service, dbContext, instanceId, workloadInstanceId) = await ArrangeAsync(
            nameof(A_request_aborted_after_the_teardown_is_confirmed_still_removes_the_instance),
            lifecycle: db => new TerminatingLifecycle(db),
            interceptors: [new AtInstanceRemoval(request.Cancel)]);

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
        Exception? meterRefusal = null;
        pluginInstanceManager.StopInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await using var concurrentWriter = TestDbContextFactory.Create(testName, ensureFresh: false);
            meterRefusal = await Record.ExceptionAsync(() => CreateMeterAsync(concurrentWriter, deviceId));
        });

        await service.DeleteInstanceAsync(actorUserId, instanceId, CancellationToken.None);

        meterRefusal.Should().BeOfType<Reeve.Application.Utility.UtilityMeterSourceBeingDeletedException>();
        await pluginInstanceManager.DidNotReceive().StartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        (await dbContext.PluginInstances.AsNoTracking().AnyAsync(pi => pi.Id == instanceId)).Should().BeFalse();
        await TestEventDelivery.FollowInstanceRemovalAsync(dbContext, instanceId);
        (await dbContext.LogicalDevices.AsNoTracking().AnyAsync(device => device.Id == deviceId)).Should().BeFalse();
        (await dbContext.UtilityMeters.AsNoTracking().AnyAsync()).Should().BeFalse();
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

    private async Task<(PluginManagementService Service, ReeveDbContext DbContext, Guid InstanceId, Guid WorkloadInstanceId)> ArrangeAsync(
        string testName,
        Func<ReeveDbContext, IWorkloadLifecycleService>? lifecycle,
        bool seedWorkloadRow = true,
        ReeveDbContext? settingsContext = null,
        IEnumerable<IInterceptor>? interceptors = null,
        IPluginInstanceLifecycleWriter? lifecycleWriter = null,
        bool enabled = true,
        IChangeChannel? changes = null)
    {
        var dbContext = changes is null
            ? TestDbContextFactory.Create(testName, interceptors: interceptors)
            : WatchedDbContext.Create(testName, changes);
        var instanceId = Guid.NewGuid();
        var workloadInstanceId = Guid.NewGuid();

        dbContext.PluginInstances.Add(
            new PluginInstance(instanceId, PluginTypeId, "Kamera", enabled, systemClock.UtcNow));
        if (seedWorkloadRow)
        {
            dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(workloadInstanceId, instanceId));
        }

        await dbContext.SaveAllAsync();

        var service = new PluginManagementService(
            dbContext,
            new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: null),
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            pluginInstanceManager,
            Substitute.For<Reeve.Infrastructure.Plugins.Operations.IPluginOperations>(),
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
            workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), businessEvents: NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(),             artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            pluginTypes: Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(pluginInstanceManager),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: TestPluginFlows.InProcess(pluginInstanceManager),
            lifecycleWriter: lifecycleWriter, oauthTokenStore: TestPluginSignIn.Tokens(), reauthAlert: TestPluginSignIn.Alert(), workloadWrites: new Reeve.Infrastructure.IntegrationTests.Workloads.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());

        return (service, dbContext, instanceId, workloadInstanceId);
    }

    private static void Fault(bool faulting)
    {
        if (faulting)
            throw new InvalidOperationException("database hiccup");
    }

    private IInstanceRemovalHandler RunningPlugin(Guid instanceId, Func<Task> release)
    {
        var plugin = Substitute.For<IReevePlugin, IInstanceRemovalHandler>();
        var handler = (IInstanceRemovalHandler)plugin;
        handler.OnInstanceRemovingAsync(default).ReturnsForAnyArgs(_ => release());
        pluginInstanceManager.GetPlugin(instanceId).Returns(plugin);
        return handler;
    }

    private int Stops() =>
        pluginInstanceManager.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IPluginInstanceManager.StopInstanceAsync));

    private IEnumerable<string> RemovalOutcomes() =>
        auditWriter.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<Reeve.Application.Auditing.AuditEntry>()
            .Where(entry => entry.Action == "plugin.removal_notice")
            .Select(entry => System.Text.Json.JsonSerializer.Serialize(entry.Metadata));

    private static async Task AssertDeletingAndDisabledAsync(ReeveDbContext dbContext, Guid instanceId)
    {
        var row = await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId);
        row.IsDeleting.Should().BeTrue();
        row.IsEnabled.Should().BeFalse();
    }

    private Task CreateMeterAsync(ReeveDbContext dbContext, Guid deviceId) =>
        new Reeve.Infrastructure.Utility.UtilityMeterService(dbContext, systemClock, TestAccessContexts.Create(dbContext),
                Substitute.For<Reeve.Application.Devices.ModelFindings.IObjectFindings>(),
                new Reeve.Infrastructure.Utility.PluginDeletionMeterSourceGuard(dbContext),
                Substitute.For<Reeve.Application.Devices.IDeviceService>())
            .CreateMeterAsync(Guid.NewGuid(), new Reeve.Contracts.CreateUtilityMeterRequest(
                "Main meter", "Electricity", deviceId, "energy", "kWh", "CumulativeCounter", null, null, true, null));

    private async Task<Guid> SeedMeteredDeviceAsync(ReeveDbContext dbContext, Guid instanceId)
    {
        var deviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(deviceId, "EnergyMeter", "Mains",
            null, new DeviceSource(instanceId, "mains", "EnergyMeter", "1.0.0", systemClock.UtcNow), systemClock.UtcNow));
        await dbContext.SaveAllAsync();
        return deviceId;
    }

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

    private sealed class AtInstanceRemoval(Action action) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("integration.plugin_instances", StringComparison.Ordinal)
                && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                action();
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class PausedAtMeterCheck : DbCommandInterceptor
    {
        private Func<Task>? whilePaused;

        public void Arm(Func<Task> action) => whilePaused = action;

        public override async ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData,
            InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("utility_meters", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref whilePaused, null) is { } action)
            {
                await action();
            }

            return result;
        }
    }

    private sealed class PausedAfterMeterInsert : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource inserted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Inserted => inserted.Task;

        public void Release() => release.TrySetResult();

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            inserted.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class TerminatingLifecycle(ReeveDbContext dbContext) : IWorkloadLifecycleService
    {
        public Task<WorkloadForgetResult> ForgetAsync(
            Guid workloadInstanceId, Guid? actingUserId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public bool ClobberAlways { get; init; }

        public bool Unreachable { get; set; }

        public Guid? Spared { get; init; }

        public async Task BeginUninstallAsync(
            Guid pluginInstanceId, WorkloadRetention retention, CancellationToken cancellationToken = default)
        {
            if (Unreachable)
            {
                return;
            }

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
