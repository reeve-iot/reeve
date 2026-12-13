using System.Diagnostics.Metrics;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.External;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Infrastructure.Plugins.Pools.Files;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledStartPathTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private PooledRig rig = null!;
    private PoolHostFakes host = null!;
    private PluginInstanceManager? manager;

    public async ValueTask InitializeAsync()
    {
        rig = await PooledRig.StartAsync();
        host = PoolHostFakes.Create();
        HostServicesAre(host.Host);
    }

    public async ValueTask DisposeAsync()
    {
        if (manager is not null)
        {
            await manager.StopAllAsync(CancellationToken.None);
        }

        await rig.DisposeAsync();
    }

    [Fact]
    public async Task An_instance_of_a_native_type_starts_in_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetInputPlugin(_instanceId).Should().NotBeNull();
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(_instanceId);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task A_start_whose_build_cannot_be_listed_fails_with_the_text_that_names_the_file()
    {
        var second = await rig.AddPoolAsync("second");
        rig.Assignments.Assign(FixtureTypeId, "second");
        var lists = new FakeFileLists();
        lists.Fail(PluginFileFailures.FileCannotBeRead("bin/Pool.dll"));
        InstallPoolFixture();
        SetConfig();
        var types = PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments,
            offers: new PoolFileOffers(lists, TestPoolLaunches.Child(), NullLogger<PoolFileOffers>.Instance));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Contain("bin/Pool.dll").And.NotContain(_root);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        second.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
        rig.Bindings.InstancesBoundTo(second.ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_after_the_pool_process_was_lost_fails_with_the_pool_not_running_text_and_does_not_say_the_type_cannot_run_in_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing();
        await rig.LoseReplica();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Contain(PooledPlugin.PoolNotRunningMessage).And.NotContain("cannot run in the pool");
        failed.Version.Should().BeNull("a lost pool is not the version's own failure");
        failed.RepeatsOnBoot.Should().BeFalse();
    }

    [Fact]
    public async Task A_start_with_no_pool_published_fails_with_the_pool_not_running_text_and_the_existing_recovery_selects_the_instance_again()
    {
        InstallPoolFixture();
        SetConfig();
        var types = PooledFactories.TypesOver(
            new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time, options: new PluginsOptions { PluginsDirectory = _root });
        manager = NewManager(pooledTypes: types);

        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp);
        rig.Time.Advance(PooledPlugin.PoolComesUp);

        var failed = (await start.WaitAsync(HangGuard)).Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Contain(PluginCallCodes.PoolNotRunning).And.NotContain("cannot run in the pool");
        failed.Version.Should().BeNull("a pool that never came up is not the version's own failure");
        failed.RepeatsOnBoot.Should().BeFalse();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task An_instance_that_met_no_pool_three_times_is_due_again_at_the_next_sweep()
    {
        manager = ManagerWithNoPool();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await StartMeetingNoPoolAsync(attempt);
            manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], $"attempt {attempt} met no pool");
        }

        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning);
    }

    [Fact]
    public async Task A_start_that_was_running_when_its_pool_ended_still_backs_off()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(TestPoolLaunches.ChildFailures().PoolNotRunning(PoolIds.Default)));

        await RecoverAsync();
        await RecoverAsync();

        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_whose_describe_overran_its_budget_backs_off_and_the_next_sweep_skips_it()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(TestPoolLaunches.ChildFailures().DescribeOverran(FixtureTypeId, PoolIds.Default, PooledTypeVerification.DescribeBudget)));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Version.Should().BeNull("an overrun is not the version's own failure");
        failed.RepeatsOnBoot.Should().BeFalse();
        failed.Reason.Should().Contain(FixtureTypeId).And.NotContain("not running");
        failed.UnsettledPoolId.Should().Be(PoolIds.Default);
        failed.AwayPoolId.Should().BeNull();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(FixtureTypeId).And.NotContain("not running");
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "the first retry of a failed start is due at once");
        await RecoverAsync();
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty("the second failure was recorded and its back-off is not due");
    }

    [Fact]
    public async Task A_start_whose_describe_overran_in_a_pool_that_connects_from_outside_carries_the_pool_and_is_not_one_that_met_no_pool()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(TestPoolLaunches.ChildFailures().DescribeOverran(FixtureTypeId, "second", PooledTypeVerification.DescribeBudget)));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UnsettledPoolId.Should().Be("second");
        failed.AwayPoolId.Should().BeNull();
        failed.Version.Should().BeNull();
        failed.RepeatsOnBoot.Should().BeFalse();
    }

    [Fact]
    public async Task A_start_whose_describe_ended_with_a_session_of_a_pool_that_connects_from_outside_carries_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(TestPoolLaunches.ChildFailures().PoolEndedDuringVerification(FixtureTypeId, "second")));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UnsettledPoolId.Should().Be("second");
        failed.AwayPoolId.Should().BeNull();
    }

    [Fact]
    public async Task A_start_whose_session_ended_in_create_in_a_pool_that_connects_from_outside_carries_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        var failure = TestPoolLaunches.ChildFailures().Map(new PoolCallException(PoolCallCodes.SessionEnded, "ended"), "second");
        manager = NewManager(pooledTypes: TypesWhoseStartFails(failure));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UnsettledPoolId.Should().Be("second");
        failed.AwayPoolId.Should().BeNull();
    }

    [Fact]
    public async Task A_start_whose_session_ended_in_the_default_pool_carries_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        var failure = TestPoolLaunches.ChildFailures().Map(new PoolCallException(PoolCallCodes.SessionEnded, "ended"), PoolIds.Default);
        manager = NewManager(pooledTypes: TypesWhoseStartFails(failure));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UnsettledPoolId.Should().Be(PoolIds.Default);
        failed.AwayPoolId.Should().BeNull();
    }

    [Fact]
    public async Task A_hot_activation_whose_start_ended_with_the_default_pool_asks_for_no_restart_and_names_the_pool_in_the_install_log()
    {
        InstallPoolFixture();
        SetConfig();
        var failure = TestPoolLaunches.ChildFailures().Map(new PoolCallException(PoolCallCodes.SessionEnded, "ended"), PoolIds.Default);
        manager = NewManager(pooledTypes: TypesWhoseStartFails(failure));
        var install = new RecordingLogger<PluginInstanceManager>();
        var registration = new ActivationCall(
            CallKind.Registration, new FaultSubject.Registration(FixtureTypeId), new CallResult.Ok("1.0.0"));

        var outcome = await PluginHotActivation.HotLoadNativeInstanceAsync(
            manager, _instanceId, isEnabled: true, "1.0.0", registration, install, CancellationToken.None).WaitAsync(HangGuard);

        outcome.Remedy.Should().Be(ActivationRemedy.None);
        manager.GetRequiresRestart(_instanceId).Should().BeNull();
        var line = install.Entries.Should().ContainSingle(entry => entry.Message.StartsWith("Plugin install:", StringComparison.Ordinal)).Subject.Message;
        line.Should().Contain("did not start in the pool 'default' (").And.NotContain("own code");
    }

    [Fact]
    public async Task A_start_whose_deadline_passed_in_create_in_a_pool_that_connects_from_outside_carries_no_pool()
    {
        InstallPoolFixture();
        SetConfig();
        var failure = TestPoolLaunches.ChildFailures().Map(new PoolCallException(PoolCallCodes.DeadlineExceeded, "late"), "second");
        manager = NewManager(pooledTypes: TypesWhoseStartFails(failure));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.UnsettledPoolId.Should().BeNull();
        failed.AwayPoolId.Should().BeNull();
    }

    [Fact]
    public async Task A_start_whose_describe_ended_with_the_pool_backs_off_and_the_next_sweep_skips_it()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(TestPoolLaunches.ChildFailures().PoolEndedDuringVerification(FixtureTypeId, PoolIds.Default)));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Version.Should().BeNull();
        failed.RepeatsOnBoot.Should().BeFalse();
        await RecoverAsync();
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_refused_for_a_missing_proxy_address_is_retried_with_the_recovery_back_off()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(PooledCallFailures.ProxyAddressMissing(FixtureTypeId, "second")));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.RepeatsOnBoot.Should().BeFalse();
        failed.Version.Should().Be("1.0.0");
        failed.Reason.Should().Contain("Plugins:Pools:EgressProxy");
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().Equal([_instanceId], "the first retry of a failed start is due at once");
        await RecoverAsync();
        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty("the second failure was recorded and its back-off is not due");
    }

    [Fact]
    public async Task A_start_that_failed_in_the_plugin_still_backs_off()
    {
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: TypesWhoseStartFails(new InvalidOperationException("the plugin refused")));

        await RecoverAsync();
        await RecoverAsync();

        manager.SelectInstancesNeedingRecovery([(_instanceId, FixtureTypeId)]).Should().BeEmpty();
    }

    [Fact]
    public async Task A_repeated_start_without_the_default_pool_is_logged_at_information_once_and_never_as_an_error()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        manager = ManagerWithNoPool(logger);

        for (var attempt = 1; attempt <= 3; attempt++)
            await StartMeetingNoPoolAsync(attempt);

        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(1);
        Count(logger, LogLevel.Debug, "Failed to start plugin instance").Should().Be(2);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task The_sweep_reports_an_instance_that_meets_no_pool_at_the_warning_level_once_and_at_debug_while_it_repeats()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        manager = ManagerWithNoPool(logger);
        _records.MarkBootFinished();

        for (var sweep = 1; sweep <= 4; sweep++)
            await SweepMeetingNoPoolAsync(sweep);

        await Spin.UntilAsync(() => Count(logger, LogLevel.Debug, "met no pool") == 4, HangGuard);
        Count(logger, LogLevel.Warning, "re-attempting start").Should().Be(1);
        Count(logger, LogLevel.Debug, "re-attempting start").Should().Be(3);
        Count(logger, LogLevel.Warning, "failed again").Should().Be(0);
        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(1);
        Count(logger, LogLevel.Error, "Failed to start plugin instance").Should().Be(0);
    }

    [Fact]
    public async Task A_sweep_start_for_a_pool_that_connects_from_outside_fails_at_once_and_frees_the_lane()
    {
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(pooledTypes: ManagerTypesAssigned());
        _records.MarkBootFinished();
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);

        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning).And.Contain("the pool 'ghost' is not connected");
        var again = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        again.Should().BeOfType<CallResult.Gone>("the lane is free and the instance is not running");
        rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "the start did not wait for the pool");
    }

    [Fact]
    public async Task A_lost_pool_that_connects_from_outside_has_its_instances_stopped_and_reported_without_a_wait()
    {
        var second = await rig.AddPoolAsync("second");
        rig.Assignments.Assign(FixtureTypeId, "second");
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(pooledTypes: ManagerTypesAssigned());
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        var waits = rig.Time.CreatedCount(PooledPlugin.PoolComesUp);
        var restarting = Substitute.For<IPluginInstanceManager>();
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        restarting.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
            restarted.TrySetResult(result);
            return result;
        });
        var seen = new CountingPublications(rig.Publications);
        var loss = new PoolLossRecovery(seen, rig.Bindings, restarting, Substitute.For<IExternalPoolSessions>(), Substitute.For<IPoolLossOutage>(), NullLogger<PoolLossRecovery>.Instance);
        using var lossService = loss;
        await loss.StartAsync(CancellationToken.None);
        await seen.WhenSeenAsync(2).WaitAsync(HangGuard);

        try
        {
            await second.LoseAsync();
            var result = await restarted.Task.WaitAsync(HangGuard);

            result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Contain("the pool 'second' is not connected");
            manager.IsInstanceRunning(_instanceId).Should().BeFalse("the instance was stopped");
            manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain(PluginCallCodes.PoolNotRunning);
            rig.Time.CreatedCount(PooledPlugin.PoolComesUp).Should().Be(waits, "the restart did not wait for the pool");
        }
        finally
        {
            await loss.StopAsync(CancellationToken.None).WaitAsync(HangGuard);
        }
    }

    [Fact]
    public async Task A_failure_of_another_kind_ends_the_stretch_and_the_next_start_without_a_pool_is_reported_in_full_again()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        InstallPoolFixture();
        SetConfig();
        var noPool = PooledFactories.TypesOver(
            new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root });
        var types = new SwitchableTypes(noPool);
        manager = NewManager(logger: logger, pooledTypes: types);
        await StartMeetingNoPoolAsync(1);
        await StartMeetingNoPoolAsync(2);
        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(1);

        types.Current = TypesWhoseStartFails(new InvalidOperationException("the plugin refused"));
        await RecoverAsync();
        types.Current = noPool;
        await StartMeetingNoPoolAsync(3);

        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(2);
        Count(logger, LogLevel.Error, "Failed to start plugin instance").Should().Be(1, "only the failure that is no missing pool is an error");
    }

    [Fact]
    public async Task A_success_ends_the_stretch_and_the_next_start_without_a_pool_is_reported_in_full_again()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        InstallPoolFixture();
        SetConfig();
        var noPoolTime = new ObservedTimeProvider();
        var noPool = PooledFactories.TypesOver(
            new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, noPoolTime,
            options: new PluginsOptions { PluginsDirectory = _root });
        var types = new SwitchableTypes(noPool);
        manager = NewManager(logger: logger, pooledTypes: types);
        for (var attempt = 1; attempt <= 2; attempt++)
            await StartMeetingNoPoolAsync(noPoolTime, attempt);

        types.Current = ManagerTypes();
        manager.TryRequestStart(_instanceId, out var started).Should().BeTrue();
        RequireOk((await started.WaitAsync(HangGuard)).Result);
        manager.UnregisterTestPlugin(_instanceId).Should().BeTrue();
        types.Current = noPool;
        await StartMeetingNoPoolAsync(noPoolTime, 3);

        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(2);
        Count(logger, LogLevel.Error, "Failed to start plugin instance").Should().Be(0);
    }

    [Fact]
    public async Task A_stop_ends_the_stretch_and_the_next_start_without_a_pool_is_reported_in_full_again()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        var (_, types) = SwitchableNoPoolTypes();
        manager = NewManager(logger: logger, pooledTypes: types);
        await StartMeetingNoPoolAsync(1);
        await StartMeetingNoPoolAsync(2);

        await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await StartMeetingNoPoolAsync(3);

        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(2);
        Count(logger, LogLevel.Error, "Failed to start plugin instance").Should().Be(0);
    }

    [Fact]
    public async Task An_explicit_start_ends_the_stretch_and_its_failure_without_a_pool_is_reported_in_full_again()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        var (_, types) = SwitchableNoPoolTypes();
        manager = NewManager(logger: logger, pooledTypes: types);
        await StartMeetingNoPoolAsync(1);
        await StartMeetingNoPoolAsync(2);

        var explicitStart = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await FailWaitForPoolAsync(3);
        await explicitStart.WaitAsync(HangGuard);

        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(2);
        Count(logger, LogLevel.Error, "Failed to start plugin instance").Should().Be(0);
    }

    [Fact]
    public async Task A_grant_convergence_does_not_end_the_stretch_of_a_start_that_meets_no_default_pool()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        var (_, types) = SwitchableNoPoolTypes();
        manager = NewManager(logger: logger, pooledTypes: types);
        await StartMeetingNoPoolAsync(1);
        await StartMeetingNoPoolAsync(2);

        ((IRunningPluginGrants)manager).ResetRecoveryBackoffs();
        await StartMeetingNoPoolAsync(3);

        Count(logger, LogLevel.Information, "waits for the pool default, which is not running.").Should().Be(1);
        Count(logger, LogLevel.Error, "Failed to start plugin instance").Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_waits_for_a_pool_that_connects_from_outside_logs_one_Information_line_and_no_Error()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(logger: logger, pooledTypes: ManagerTypesAssigned());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().BeOfType<CallResult.Failed>().Which.AwayPoolId.Should().Be("ghost");
        Count(logger, LogLevel.Information, $"Plugin instance {_instanceId} ({FixtureTypeId}) waits for the pool ghost, which is not connected.").Should().Be(1);
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Starts_that_meet_a_pool_that_connects_from_outside_and_is_away_record_one_occurrence_for_the_stretch()
    {
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(pooledTypes: ManagerTypesAssigned());

        await RecoverAsync();
        await RecoverAsync();
        await RecoverAsync();

        var occurrences = Occurrences(FixtureTypeId);
        occurrences.Should().ContainSingle().Which.Count.Should().Be(1);
        occurrences.Single().LatestReason.Should().Contain("ghost").And.Contain("not connected");
    }

    [Fact]
    public async Task Starts_that_meet_the_default_pool_when_it_is_away_record_one_occurrence_for_the_stretch()
    {
        manager = ManagerWithNoPool();

        await StartMeetingNoPoolAsync(1);
        await StartMeetingNoPoolAsync(2);
        await StartMeetingNoPoolAsync(3);

        var occurrences = Occurrences(FixtureTypeId);
        occurrences.Should().ContainSingle().Which.Count.Should().Be(1);
        occurrences.Single().LatestReason.Should().Contain(PoolIds.Default).And.Contain("not running");
    }

    [Fact]
    public async Task A_hot_activation_whose_start_met_no_default_pool_asks_for_no_restart_and_names_the_pool_in_the_install_log()
    {
        manager = ManagerWithNoPool();
        var install = new RecordingLogger<PluginInstanceManager>();
        var registration = new ActivationCall(
            CallKind.Registration, new FaultSubject.Registration(FixtureTypeId), new CallResult.Ok("1.0.0"));

        var hotLoad = PluginHotActivation.HotLoadNativeInstanceAsync(
            manager, _instanceId, isEnabled: true, "1.0.0", registration, install, CancellationToken.None);
        await FailWaitForPoolAsync(1);
        var outcome = await hotLoad.WaitAsync(HangGuard);

        outcome.Remedy.Should().Be(ActivationRemedy.None);
        manager.GetRequiresRestart(_instanceId).Should().BeNull();
        var line = install.Entries.Should().ContainSingle(entry => entry.Message.StartsWith("Plugin install:", StringComparison.Ordinal)).Subject.Message;
        line.Should().Contain($"did not start in the pool 'default' (").And.Contain("not running");
        line.Should().NotContain("connects from outside").And.NotContain("own code");
    }

    [Fact]
    public async Task A_later_stretch_of_an_away_pool_records_its_own_occurrence()
    {
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(pooledTypes: ManagerTypesAssigned());
        await RecoverAsync();
        await RecoverAsync();
        await RecoverAsync();
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.Count.Should().Be(1);
        var ghost = await rig.AddPoolAsync("ghost");
        manager.TryRequestStart(_instanceId, out var started).Should().BeTrue();
        RequireOk((await started.WaitAsync(HangGuard)).Result);
        manager.UnregisterTestPlugin(_instanceId).Should().BeTrue();
        await ghost.LoseAsync();

        await RecoverAsync();
        await RecoverAsync();

        var occurrences = Occurrences(FixtureTypeId);
        occurrences.Should().ContainSingle().Which.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_grant_convergence_does_not_end_the_stretch_of_a_start_that_waits_for_a_pool_that_connects_from_outside()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(logger: logger, pooledTypes: ManagerTypesAssigned());
        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        ((IRunningPluginGrants)manager).ResetRecoveryBackoffs();
        await RecoverAsync();

        Count(logger, LogLevel.Information, "waits for the pool ghost, which is not connected.").Should().Be(1);
    }

    [Fact]
    public async Task A_second_start_of_the_same_stretch_logs_nothing_above_Debug()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(logger: logger, pooledTypes: ManagerTypesAssigned());
        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        var afterFirst = logger.Entries.Count(entry => entry.Level > LogLevel.Debug);

        await RecoverAsync();
        await RecoverAsync();

        afterFirst.Should().Be(1);
        logger.Entries.Count(entry => entry.Level > LogLevel.Debug).Should().Be(afterFirst);
        Count(logger, LogLevel.Debug, "Failed to start plugin instance").Should().Be(2);
    }

    [Fact]
    public async Task A_start_whose_replica_was_lost_before_the_describe_carries_the_pool_and_logs_no_Error()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "second");
        using var lost = new CancellationTokenSource();
        await lost.CancelAsync();
        var replicas = Substitute.For<IPoolReplicas>();
        replicas.TryGetLocal("second").Returns(new PoolReplica("second", PoolReplicaId.New(), Environment.ProcessId, Substitute.For<IPoolCaller>(), lost.Token));
        var audit = new ServiceCollection().AddSingleton(Substitute.For<Reeve.Application.Auditing.IAuditWriter>()).BuildServiceProvider();
        var verification = new PooledTypeVerification(
            TimeProvider.System, new PoolCalls(() => replicas, TestPoolLaunches.Child()), InertFileOffers.Instance, () => TestPluginRuntimeRecords.Create(),
            audit.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(), NullLogger<PooledTypeVerification>.Instance);
        var types = PooledFactories.TypesOver(
            replicas, new PoolCalls(() => replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: verification);
        manager = NewManager(logger: logger, pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        result.Should().BeOfType<CallResult.Failed>().Which.AwayPoolId.Should().Be("second");
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        Count(logger, LogLevel.Information, "waits for the pool second, which is not connected.").Should().Be(1);
    }

    [Fact]
    public async Task A_start_that_met_no_default_pool_is_not_counted()
    {
        using var meters = new ScopedMeterFactory();
        using var errors = new PluginErrorCounter(meters);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(
            metrics: new Reeve.Application.Telemetry.DomainMetrics(meters),
            pooledTypes: PooledFactories.TypesOver(
                new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time,
                options: new PluginsOptions { PluginsDirectory = _root }));

        await StartMeetingNoPoolAsync(1);
        await StartMeetingNoPoolAsync(2);
        await StartMeetingNoPoolAsync(3);

        errors.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_waits_for_a_pool_that_connects_from_outside_is_not_counted()
    {
        using var meters = new ScopedMeterFactory();
        using var errors = new PluginErrorCounter(meters);
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        manager = NewManager(metrics: new Reeve.Application.Telemetry.DomainMetrics(meters), pooledTypes: ManagerTypesAssigned());

        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await RecoverAsync();
        await RecoverAsync();

        errors.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_failure_that_is_no_missing_pool_is_counted_at_every_start()
    {
        using var meters = new ScopedMeterFactory();
        using var errors = new PluginErrorCounter(meters);
        InstallPoolFixture();
        SetConfig();
        manager = NewManager(metrics: new Reeve.Application.Telemetry.DomainMetrics(meters), pooledTypes: TypesWhoseStartFails(new InvalidOperationException("the plugin refused")));

        await RecoverAsync();
        await RecoverAsync();

        errors.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_fault_keeps_its_pool_while_the_next_attempt_runs()
    {
        InstallPoolFixture();
        SetConfig();
        rig.Assignments.Assign(FixtureTypeId, "ghost");
        var waiting = PooledFactories.TypesOver(
            new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root });
        var types = new SwitchableTypes(ManagerTypesAssigned());
        manager = NewManager(pooledTypes: types);
        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        var snapshot = (IPluginFaultSnapshot)manager;
        snapshot.StandingFaults().Should().ContainSingle().Which.AwayPoolId.Should().Be("ghost");
        types.Current = waiting;

        manager.TryRequestStart(_instanceId, out var attempt).Should().BeTrue();
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, 1);
        var during = snapshot.StandingFaults();

        during.Should().ContainSingle().Which.Should().Match<StandingPluginFault>(
            fault => fault.InstanceId == _instanceId && fault.AwayPoolId == "ghost" && fault.Message.Contains("the pool 'ghost' is not connected", StringComparison.Ordinal));
        rig.Time.Advance(PooledPlugin.PoolComesUp);
        await attempt.WaitAsync(HangGuard);
        snapshot.StandingFaults().Should().ContainSingle().Which.AwayPoolId.Should().Be(PoolIds.Default, "a failure for lack of the launched pool carries that pool");
    }

    private sealed class ScopedMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            lock (meters)
                meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            lock (meters)
            {
                foreach (var meter in meters)
                    meter.Dispose();
            }
        }
    }

    private sealed class PluginErrorCounter : IDisposable
    {
        private readonly MeterListener listener = new();
        private long count;

        public PluginErrorCounter(IMeterFactory factory)
        {
            listener.InstrumentPublished = (instrument, subscribed) =>
            {
                if (ReferenceEquals(instrument.Meter.Scope, factory) && instrument.Name == "reeve_plugin_errors_total")
                    subscribed.EnableMeasurementEvents(instrument);
            };
            listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => Interlocked.Add(ref count, measurement));
            listener.Start();
        }

        public long Count => Interlocked.Read(ref count);

        public void Dispose() => listener.Dispose();
    }

    private (IPooledPluginTypes NoPool, SwitchableTypes Types) SwitchableNoPoolTypes()
    {
        InstallPoolFixture();
        SetConfig();
        var noPool = PooledFactories.TypesOver(
            new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root });
        return (noPool, new SwitchableTypes(noPool));
    }

    private sealed class SwitchableTypes(IPooledPluginTypes current) : IPooledPluginTypes
    {
        public IPooledPluginTypes Current { get; set; } = current;

        public PooledTypeSelection FactoryAt(string pluginTypeId, string assemblyPath) => Current.FactoryAt(pluginTypeId, assemblyPath);
    }

    private static int Count(RecordingLogger<PluginInstanceManager> logger, LogLevel level, string fragment) =>
        logger.Entries.Count(entry => entry.Level == level && entry.Message.Contains(fragment, StringComparison.Ordinal));

    private PluginInstanceManager ManagerWithNoPool(RecordingLogger<PluginInstanceManager>? logger = null)
    {
        InstallPoolFixture();
        SetConfig();
        return NewManager(
            logger: logger,
            pooledTypes: PooledFactories.TypesOver(
                new NeverPublishedReplicas(), new PoolCalls(() => new NeverPublishedReplicas(), TestPoolLaunches.Child()), rig.Bindings, rig.Time,
                options: new PluginsOptions { PluginsDirectory = _root }));
    }

    private async Task StartMeetingNoPoolAsync(int attempt) => await StartMeetingNoPoolAsync(rig.Time, attempt);

    private async Task StartMeetingNoPoolAsync(ObservedTimeProvider time, int attempt)
    {
        manager!.TryRequestStart(_instanceId, out var completion).Should().BeTrue();
        await time.WaitForTimerAsync(PooledPlugin.PoolComesUp, attempt);
        time.Advance(PooledPlugin.PoolComesUp);
        await completion.WaitAsync(HangGuard);
    }

    private async Task SweepMeetingNoPoolAsync(int sweep)
    {
        (await manager!.RecoverEnabledInstancesAsync(CancellationToken.None).WaitAsync(HangGuard)).Should().Be(1, $"sweep {sweep} finds the instance due");
        await FailWaitForPoolAsync(sweep);
        await manager.SettledAsync(_instanceId).WaitAsync(HangGuard);
    }

    private async Task FailWaitForPoolAsync(int occurrence)
    {
        await rig.Time.WaitForTimerAsync(PooledPlugin.PoolComesUp, occurrence);
        rig.Time.Advance(PooledPlugin.PoolComesUp);
    }

    private async Task RecoverAsync()
    {
        manager!.TryRequestStart(_instanceId, out var completion).Should().BeTrue();
        await completion.WaitAsync(HangGuard);
    }

    private static IPooledPluginTypes TypesWhoseStartFails(Exception failure)
    {
        var plugin = Substitute.For<IReevePlugin>();
        plugin.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(failure));
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(FixtureTypeId);
        factory.Create(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<IPluginHostServices>()).Returns(plugin);
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>()).Returns(new PooledTypeSelection.Selected(factory, "1.0.0"));
        return types;
    }

    [Fact]
    public async Task A_pooled_instance_is_logged_as_started_in_its_pool_and_not_in_an_isolated_context()
    {
        InstallPoolFixture();
        SetConfig();
        var logger = new RecordingLogger<PluginInstanceManager>();
        manager = ManagerListing(logger);

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        logger.Entries.Select(entry => entry.Message).Should().Contain(message => message.Contains("started in pool default", StringComparison.Ordinal))
            .And.NotContain(message => message.Contains("isolated ALC context", StringComparison.Ordinal) && message.Contains("started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_type_fails_the_start_with_its_problem_and_records_the_occurrence()
    {
        InstallPoolFixture();
        SetConfig();
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>())
            .Returns(new PooledTypeSelection.Refused("declaration_mismatch", "The plugin does not match its manifest at factory.displayName.", RepeatsOnBoot: true));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be("The plugin does not match its manifest at factory.displayName.");
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Contain("factory.displayName");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().StartWith("declaration_mismatch");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_verification_refusal_of_the_start_faults_the_instance_with_the_problem_and_records_code_and_problem()
    {
        InstallPoolFixture();
        SetConfig();
        const string problem = "The plugin does not match its manifest at factory.displayName.";
        var plugin = Substitute.For<IReevePlugin>();
        plugin.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(PooledCallFailures.Verification(PluginCallCodes.DeclarationMismatch, problem)));
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(FixtureTypeId);
        factory.Create(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<IPluginHostServices>()).Returns(plugin);
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>()).Returns(new PooledTypeSelection.Selected(factory, "1.0.0"));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be(problem);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Be(problem);
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().Be($"{PluginCallCodes.DeclarationMismatch}: {problem}");
    }

    [Fact]
    public async Task A_verification_verdict_at_start_marks_the_failed_start_as_repeating_at_the_target_version()
    {
        InstallPoolFixture();
        SetConfig();
        var plugin = Substitute.For<IReevePlugin>();
        plugin.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(
            PooledCallFailures.Verification(PluginCallCodes.DeclarationMismatch, "The plugin does not match its manifest.")));
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(FixtureTypeId);
        factory.Create(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<IPluginHostServices>()).Returns(plugin);
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>()).Returns(new PooledTypeSelection.Selected(factory, "1.0.0"));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.RepeatsOnBoot.Should().BeTrue();
        failed.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_type_selection_refusal_at_start_marks_the_failed_start_as_repeating_at_the_target_version()
    {
        InstallPoolFixture();
        SetConfig();
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>())
            .Returns(new PooledTypeSelection.Refused("no_manifest_names_the_build", "No manifest names this build.", RepeatsOnBoot: true));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.RepeatsOnBoot.Should().BeTrue();
        failed.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_type_selection_refusal_that_does_not_repeat_fails_the_start_without_a_version_and_faults_the_instance()
    {
        InstallPoolFixture();
        SetConfig();
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>())
            .Returns(new PooledTypeSelection.Refused("signing_info_unavailable", "The installation record could not be read.", RepeatsOnBoot: false));
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.RepeatsOnBoot.Should().BeFalse();
        failed.Version.Should().BeNull("a refusal that does not repeat is not the version's own fault");
        _records.Get(_instanceId)!.Status.Should().Be(InstanceStatus.Faulted);
        _records.Get(_instanceId)!.Version.Should().Be("1.0.0");
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.Should().Match<FaultOccurrences>(
            occurrence => occurrence.Key.Version == "1.0.0" && occurrence.LatestReason.StartsWith("signing_info_unavailable", StringComparison.Ordinal));
        var outcome = ActivationOutcome.Ran("1.0.0", [new ActivationCall(CallKind.Start, new FaultSubject.Instance(_instanceId), failed)], hostFailure: null, stopping: false);
        ActivationRemedyFunction.Classify(outcome, partsAfterRestart: null).Remedy.Should().Be(ActivationRemedy.Restart);
    }

    [Fact]
    public async Task An_entry_refusal_at_start_marks_the_failed_start_as_repeating_at_the_target_version()
    {
        InstallPoolFixture();
        SetConfig();
        File.WriteAllText(
            Path.Combine(_root, "repo", "1.0.0", InstalledPluginManifest.FileName),
            $$"""{"pluginTypeId":"{{FixtureTypeId}}","version":"1.0.0","dllAssetName":"A.dll","builds":[{"runtime":"net10.0","dllAssetName":"A.dll"}]}""");
        manager = NewManager(pooledTypes: Substitute.For<IPooledPluginTypes>());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Be("invalid_manifest");
        failed.RepeatsOnBoot.Should().BeTrue();
        failed.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task Under_RequireSignature_an_instance_start_whose_assembly_signature_is_rejected_faults_with_signature_rejected_and_sends_no_create()
    {
        InstallPoolFixture();
        SetConfig();
        RecordInstallationSigned(wrong: true);
        manager = NewManager(pooledTypes: SigningTypes());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason
            .Should().Be(Reeve.Infrastructure.Plugins.Catalogue.NativePluginRefusals.SignatureRejectedProblem(FixtureTypeId, "1.0.0"));
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().StartWith("signature_rejected: ");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task Under_RequireSignature_an_instance_start_of_a_correctly_signed_assembly_starts_in_the_pool()
    {
        InstallPoolFixture();
        SetConfig();
        RecordInstallationSigned(wrong: false);
        manager = NewManager(pooledTypes: SigningTypes());

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
    }

    [Fact]
    public async Task A_refused_type_logs_an_error_once_and_a_recovery_start_with_the_same_refusal_does_not_log_it_again()
    {
        InstallPoolFixture();
        SetConfig();
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>())
            .Returns(new PooledTypeSelection.Refused("declaration_mismatch", "The plugin does not match its manifest at factory.displayName.", RepeatsOnBoot: true));
        var logger = new RecordingLogger<PluginInstanceManager>();
        manager = NewManager(logger: logger, pooledTypes: types);

        await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        _records.MarkBootFinished();
        (await manager.RecoverEnabledInstancesAsync(CancellationToken.None)).Should().Be(1, "the refused instance is selected by the recovery sweep");
        await Spin.UntilAsync(
            () => logger.Entries.Count(entry => entry.Message.Contains("NOT started (declaration_mismatch)", StringComparison.Ordinal)) == 2,
            HangGuard, "the recovery start never ran");

        logger.Entries.Where(entry => entry.Level == LogLevel.Error && entry.Message.Contains("NOT started (declaration_mismatch)", StringComparison.Ordinal))
            .Should().ContainSingle("the repeated refusal of the recovery sweep is not new");
    }

    [Fact]
    public async Task A_type_with_no_assembly_path_and_no_registry_factory_faults_with_the_problem_text_of_its_registration_occurrence()
    {
        SetConfig();
        using (var db = NewDb())
        {
            db.PluginInstances.Add(new PluginInstance(_instanceId, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        const string problem = "The entry assembly 'PluginForPool.dll' of the plugin 'pool-fixture' 2.0.0 is missing. Reinstall the plugin.";
        manager = NewManager(pooledTypes: ManagerTypes());
        _records.RecordOccurrence(FixtureTypeId, new FaultSubject.Registration(FixtureTypeId), "2.0.0", $"entry_dll_missing: {problem}");

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be(problem);
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Be(problem);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task An_instance_of_a_plugin_without_a_declaration_faults_with_the_update_text()
    {
        InstallPoolFixture();
        SetConfig();
        var manifestPath = Path.Combine(_root, "repo", "1.0.0", InstalledPluginManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest.Remove(PluginDeclarationSchema.Member);
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        manager = ManagerListing();

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        var reason = result.Should().BeOfType<CallResult.Failed>().Which.Reason;
        reason.Should().Contain("Update it").And.NotContain("is not loaded");
        manager.GetHealthSnapshot(_instanceId).FaultedReason.Should().Be(reason);
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().StartWith("declaration_missing: ");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task An_instance_pinned_to_another_version_starts_with_that_versions_manifest()
    {
        InstallPoolFixture();
        SetConfig();
        Install("2.0.0", "PluginForPool/PluginForPool", FixtureTypeId);
        var registry = PooledFactories.EmptyRegistry(rig.Time);
        var newer = PooledFactories.FactoriesOver(rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time)
            .Create(FixtureTypeId, "2.0.0", Path.Combine(_root, "repo", "2.0.0", "PluginForPool.dll"), rig.Factory.Declared);
        registry.TryRegister(newer, PluginFactoryOrigin.HotNativeInstall, "2.0.0").Should().BeTrue();
        var types = PooledFactories.TypesOver(rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time, registry, new PluginsOptions { PluginsDirectory = _root });
        manager = NewManager(pooledTypes: types);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        result.Should().Be(new CallResult.Ok("1.0.0"));
        _records.Get(_instanceId)!.Version.Should().Be("1.0.0");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(1);
        types.FactoryAt(FixtureTypeId, Path.Combine(_root, "repo", "1.0.0", "PluginForPool.dll"))
            .Should().BeOfType<PooledTypeSelection.Selected>().Which.Factory.Should().NotBeSameAs(newer);
    }

    [Fact]
    public async Task A_wasm_type_starts_in_place_with_no_native_path()
    {
        SetConfig();
        using (var db = NewDb())
        {
            db.PluginInstances.Add(new PluginInstance(_instanceId, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        var runtime = Substitute.For<IWasmRuntime>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(Substitute.For<IWasmModule>());
        var wasm = new WasmPluginFactoryProxy(
            FixtureTypeId, "/installed/wasm/plugin.wasm",
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink, "Wasm", "A wasm type.", "notification", [], [], []),
            PluginManifestPermissions.Empty, runtime);
        manager = NewManager(registryFactory: wasm, pooledTypes: new ScriptedPooledTypes((_, _) => throw new InvalidOperationException("a wasm type asks no pool type")), registryTypeId: FixtureTypeId);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetLoadedPlugin(_instanceId).Should().BeOfType<WasmNotificationSinkProxy>();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_host_registered_factory_starts_in_place_and_runs_its_config_flow_in_process()
    {
        SetConfig();
        using (var db = NewDb())
        {
            db.PluginInstances.Add(new PluginInstance(_instanceId, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        var hostFactory = new HostFactory();
        var scopes = Substitute.For<IPooledScopes>();
        manager = NewManager(registryFactory: hostFactory, pooledTypes: new ScriptedPooledTypes((_, _) => throw new InvalidOperationException("a host factory asks no pool type")), registryTypeId: FixtureTypeId);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        var flows = new PluginFlows(
            new InProcessPluginFlows(Registry, manager),
            new PooledPluginFlows(scopes, manager, Registry, TimeProvider.System, NullLogger<PooledPluginFlows>.Instance),
            Registry,
            manager);
        var step = await flows.ConfigStartAsync(FixtureTypeId, hostFactory, Guid.NewGuid(), CancellationToken.None);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        step.Value!.Id.Should().Be("host-step");
        await scopes.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_pooled_type_whose_assembly_is_gone_refuses_the_start_with_assembly_missing()
    {
        SetConfig();
        using (var db = NewDb())
        {
            db.PluginInstances.Add(new PluginInstance(_instanceId, FixtureTypeId, "Instance", true, DateTimeOffset.UtcNow));
            db.SaveChanges();
        }

        manager = NewManager(registryFactory: rig.Factory, pooledTypes: ManagerTypes(), registryTypeId: FixtureTypeId);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        var reason = result.Should().BeOfType<CallResult.Failed>().Which.Reason;
        reason.Should().Contain(FixtureTypeId).And.Contain("missing");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        Occurrences(FixtureTypeId).Should().ContainSingle().Which.LatestReason.Should().StartWith("assembly_missing");
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(0);
    }

    [Fact]
    public async Task A_start_that_overruns_fails_at_the_lifecycle_budget_and_the_instance_starts_again()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var logger = new RecordingLogger<PluginInstanceManager>();
        SetConfig(("start", "wait"), ("probe", probe.Path));
        manager = ManagerListing(logger);

        var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
        await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
        await AdvanceUntilCompletedAsync(clock, start);

        (await start.WaitAsync(HangGuard)).Should().BeOfType<CallResult.Failed>();
        await probe.WaitForLineAsync("disposed");
        await rig.Host.WhenCopyEnded(_instanceId);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        await Spin.UntilAsync(() => logger.Entries.Any(entry => entry.Message.Contains("The abandoned StartAsync", StringComparison.Ordinal)), HangGuard);
        await manager.AbandonedCallsSettled(_instanceId).WaitAsync(HangGuard);

        SetConfig(("start", "ok"), ("probe", probe.Path));
        var again = await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(again);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_host_call_never_runs_against_disposed_host_services_after_a_start_that_timed_out()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        var releaseDispose = Path.Combine(Path.GetDirectoryName(probe.Path)!, "release-dispose");
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var disposable = PoolHostFakes.Create(disposable: true);
        var hostDisposed = 0;
        var servedAfterDispose = 0;
        ((IAsyncDisposable)disposable.Host).When(services => services.DisposeAsync()).Do(_ => Interlocked.Exchange(ref hostDisposed, 1));
        disposable.Events.WhenForAnyArgs(events => events.DeviceStateChangedAsync(default!, default!, default))
            .Do(_ =>
            {
                if (Volatile.Read(ref hostDisposed) == 1)
                {
                    Interlocked.Increment(ref servedAfterDispose);
                }
            });
        HostServicesAre(disposable.Host);
        SetConfig(("start", "wait"), ("probe", probe.Path), ("dispose", "wait:" + releaseDispose), ("dispose-emit", "event"));
        manager = ManagerListing();
        try
        {
            var start = manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None);
            await rig.Calls.WaitForCallAsync(LifecycleTargets.Start);
            await AdvanceUntilCompletedAsync(clock, start);
            (await start.WaitAsync(HangGuard)).Should().BeOfType<CallResult.Failed>();
            await probe.WaitForLineAsync("disposing");
        }
        finally
        {
            await File.WriteAllTextAsync(releaseDispose, "released");
        }

        await rig.Host.WhenCopyEnded(_instanceId);
        await Spin.UntilAsync(
            () => Volatile.Read(ref hostDisposed) == 1,
            HangGuard,
            "the host services of the abandoned start were never disposed");
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        servedAfterDispose.Should().Be(0);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_pooled_instance_that_exposes_peer_calls_is_listed_by_the_real_manager_and_answers_through_the_pool()
    {
        InstallPoolFixture();
        SetConfig(("peer", "echo"));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var callerId = Guid.NewGuid();
        var access = new PluginPeerInvokeAccess(callerId, "caller-type", manager, Substitute.For<IPluginAuditSink>());

        var listed = manager.GetPeerCallableInstances();
        var invocation = access.InvokeAsync(FixtureTypeId, "hello");
        string answer;
        try
        {
            answer = await invocation.WaitAsync(HangGuard);
        }
        catch (TimeoutException) when (!invocation.IsCompleted)
        {
            throw new TimeoutException($"The test waited {HangGuard.TotalSeconds:0} s for the pooled peer to answer the invoke.");
        }

        var peer = listed.Should().ContainSingle().Which;
        peer.InstanceId.Should().Be(_instanceId);
        peer.PluginTypeId.Should().Be(FixtureTypeId);
        peer.Handler.ExposesPeerCalls.Should().BeTrue();
        access.GetPeers().Should().ContainSingle().Which.InstanceId.Should().Be(_instanceId);
        answer.Should().Be($"caller-type:{callerId:N}:hello");
    }

    [Fact]
    public async Task A_pooled_instance_that_hides_its_peer_handler_is_not_listed_and_cannot_be_invoked()
    {
        InstallPoolFixture();
        SetConfig(("peer", "hidden"));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var access = new PluginPeerInvokeAccess(Guid.NewGuid(), "caller-type", manager, Substitute.For<IPluginAuditSink>());

        manager.GetPeerCallableInstances().Should().BeEmpty();
        var invoke = async () =>
        {
            var invocation = access.InvokeAsync(FixtureTypeId, "hello");
            try
            {
                await invocation.WaitAsync(HangGuard);
            }
            catch (TimeoutException) when (!invocation.IsCompleted)
            {
                throw new TimeoutException($"The test waited {HangGuard.TotalSeconds:0} s for the hidden peer to refuse the invoke.");
            }
        };

        await invoke.Should().ThrowAsync<PeerPluginNotAvailableException>();
    }

    [Fact]
    public async Task Stopping_the_instance_disposes_it_in_the_pool()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        var result = await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Stopped>();
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        rig.Calls.CountOf(LifecycleTargets.Stop).Should().Be(1);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        probe.Lines().Should().ContainInOrder("stopped", "disposed");
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().BeEmpty();
    }

    [Fact]
    public async Task Reloading_a_pooled_instance_restarts_it_in_the_pool()
    {
        InstallPoolFixture();
        var probe = rig.NewProbe();
        SetConfig(("probe", probe.Path));
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None);

        RequireOk(result);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        rig.Calls.CountOf(LifecycleTargets.Create).Should().Be(2);
        rig.Calls.CountOf(LifecycleTargets.Dispose).Should().Be(1);
        probe.Lines().Count(line => line == "creating").Should().Be(2);
        rig.Bindings.InstancesBoundTo(rig.ReplicaId).Should().Equal(_instanceId);
    }

    [Fact]
    public async Task A_reload_to_the_same_version_whose_disposal_of_the_old_copy_fails_carries_no_version_and_asks_for_a_restart()
    {
        InstallPoolFixture();
        SetConfig();
        var plugin = Substitute.For<IReevePlugin>();
        plugin.StartAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        plugin.DisposeAsync().Returns(ValueTask.FromException(new InvalidOperationException("dispose broke")));
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(FixtureTypeId);
        factory.Create(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<IPluginHostServices>()).Returns(plugin);
        var types = Substitute.For<IPooledPluginTypes>();
        types.FactoryAt(FixtureTypeId, Arg.Any<string>()).Returns(new PooledTypeSelection.Selected(factory, "1.0.0"));
        manager = NewManager(pooledTypes: types);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);

        var failed = result.Should().BeOfType<CallResult.Failed>().Subject;
        failed.Version.Should().BeNull("a failed stop of the old copy is not the target version's own code");
        var outcome = ActivationOutcome.Ran("1.0.0", [new ActivationCall(CallKind.Reload, new FaultSubject.Instance(_instanceId), failed)], hostFailure: null, stopping: false);
        ActivationRemedyFunction.Classify(outcome, partsAfterRestart: null).Remedy.Should().Be(ActivationRemedy.Restart);
    }

    [Fact]
    public async Task A_reload_whose_new_pin_is_not_on_disk_fails_and_leaves_the_instance_not_running()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        using (var db = NewDb())
        {
            db.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), FixtureTypeId, "3.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(5)));
            db.SaveChanges();
        }

        var result = await manager.ReloadPluginInstanceWithResultAsync(_instanceId, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be($"Plugin type '{FixtureTypeId}' is not loaded.");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetLoadedAssemblyPaths().Should().BeEmpty();
    }

    [Fact]
    public async Task A_restart_of_an_instance_does_not_read_its_unchanged_assembly_again()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var assemblyPath = manager.GetLoadedAssemblyPaths().Single();
        var firstSha = manager.GetLoadedAssemblySha(assemblyPath);
        await manager.StopInstanceAsync(_instanceId, CancellationToken.None);
        var written = File.GetLastWriteTimeUtc(assemblyPath);
        var content = await File.ReadAllBytesAsync(assemblyPath);
        content[^1] ^= 0xFF;
        await ReplaceFileAsync(assemblyPath, content, written);

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        manager.GetLoadedAssemblySha(assemblyPath).Should().Be(firstSha, "the file has the length and write time it was hashed at");
    }

    [Fact]
    public async Task A_restart_of_an_instance_reads_an_assembly_that_was_written_since()
    {
        InstallPoolFixture();
        SetConfig();
        manager = ManagerListing();
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));
        var assemblyPath = manager.GetLoadedAssemblyPaths().Single();
        var firstSha = manager.GetLoadedAssemblySha(assemblyPath);
        await manager.StopInstanceAsync(_instanceId, CancellationToken.None);
        var written = File.GetLastWriteTimeUtc(assemblyPath);
        var content = await File.ReadAllBytesAsync(assemblyPath);
        content[^1] ^= 0xFF;
        await ReplaceFileAsync(assemblyPath, content, written.AddSeconds(5));

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        manager.GetLoadedAssemblySha(assemblyPath).Should().NotBe(firstSha);
    }

    [Fact]
    public async Task A_started_instance_gets_its_assembly_sha_from_the_shared_assembly_hashes()
    {
        InstallPoolFixture();
        SetConfig();
        var computations = new List<string>();
        var hashes = new PluginAssemblyHashes(
            NullLogger<PluginAssemblyHashes>.Instance,
            (path, cancellationToken) =>
            {
                computations.Add(path);
                return PluginAssemblyShaHasher.ComputeAsync(path, cancellationToken);
            });
        manager = NewManager(pooledTypes: ManagerTypes(), assemblyHashes: hashes);

        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None));

        var assemblyPath = manager.GetLoadedAssemblyPaths().Single();
        computations.Should().ContainSingle().Which.Should().Be(Path.GetFullPath(assemblyPath));
        manager.GetLoadedAssemblySha(assemblyPath).Should().Be(await hashes.OfAsync(assemblyPath, CancellationToken.None));
        computations.Should().HaveCount(1);
    }

    private static async Task ReplaceFileAsync(string path, byte[] content, DateTime lastWriteUtc)
    {
        var staged = path + ".replacement";
        await File.WriteAllBytesAsync(staged, content);
        File.SetLastWriteTimeUtc(staged, lastWriteUtc);
        File.Move(staged, path, overwrite: true);
    }

    private PluginInstanceManager ManagerListing(Microsoft.Extensions.Logging.ILogger<PluginInstanceManager>? logger = null)
    {
        return NewManager(logger: logger, pooledTypes: ManagerTypes());
    }

    private PooledPluginTypes SigningTypes() =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root, RequireSignature = true },
            installRecords: InstallRecordScopes());

    private void RecordInstallationSigned(bool wrong)
    {
        var assemblyPath = Directory.GetFiles(_root, "PluginForPool.dll", SearchOption.AllDirectories).Single();
        var layerDirectory = Path.GetDirectoryName(assemblyPath)!;
        BuildsLayout.Restage(layerDirectory);
        using var key = new MlDsaTestKey();
        var publicKey = key.PublicKeyBase64;
        var snapshot = key.SignedSnapshotOfBuildsLayout(layerDirectory, wrongSignature: wrong);
        using var db = NewDb();
        var installation = db.PluginInstallations.Single(row => row.PluginTypeId == FixtureTypeId);
        installation.SetSignature(SignatureStatus.Verified, publicKey);
        installation.SetArtifactSnapshot(new string('a', 64), snapshot);
        db.SaveChanges();
    }

    private PooledPluginTypes ManagerTypes() =>
        PooledFactories.TypesOver(rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time, options: new PluginsOptions { PluginsDirectory = _root });

    private PooledPluginTypes ManagerTypesAssigned() =>
        PooledFactories.TypesOver(
            rig.Replicas, new PoolCalls(() => rig.Replicas, TestPoolLaunches.Child()), rig.Bindings, rig.Time,
            options: new PluginsOptions { PluginsDirectory = _root }, assignments: rig.Assignments, verification: rig.Verifications);

    private static async Task AdvanceUntilCompletedAsync(TimerCountingTimeProvider clock, Task<CallResult> start)
    {
        using var guard = new CancellationTokenSource(HangGuard);
        while (!start.IsCompleted)
        {
            guard.Token.ThrowIfCancellationRequested();
            clock.Advance(PluginLifecycleCall.Budget);
            await Task.Yield();
        }
    }

    private sealed class HostFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => FixtureTypeId;

        public string DisplayName => "Host";

        public string Description => "A factory a host registered itself.";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep => ConfigFlowStep.InfoMessage("host-step", "Host step");

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) => new HostPlugin();

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
            Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
    }

    private sealed class HostPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
