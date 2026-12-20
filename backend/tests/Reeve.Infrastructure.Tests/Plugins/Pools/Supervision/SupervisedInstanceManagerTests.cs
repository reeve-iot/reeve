using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Application.Plugins;
using Reeve.PluginHost.Grains.Supervision;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SupervisedInstanceManagerTests
{
    private const string Type = "fixture.plugin";

    private readonly Guid owned = Guid.NewGuid();
    private readonly Guid foreign = Guid.NewGuid();
    private readonly IPooledInstances pooled = Substitute.For<IPooledInstances>();
    private readonly PluginInstanceManager manager;

    public SupervisedInstanceManagerTests()
    {
        pooled.Owns(owned).Returns(true);
        manager = SupervisionManagers.Build(Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), pooled);
    }

    private void Answers(PoolOperationKind kind, PoolOperation answer) =>
        pooled.OperateAsync(owned, kind, Arg.Any<CancellationToken>()).Returns(Task.FromResult(answer));

    private PluginInstanceManager Waiting(PluginRuntimeRecords records, FakeTimeProvider time) =>
        SupervisionManagers.Build(records, pooled, time: time);

    [Fact]
    public async Task A_supervised_wait_nudges_the_pool_and_completes_once_the_instance_runs_the_target()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "1.0.0", InstanceStatus.Running);
        var waiting = Waiting(records, new FakeTimeProvider());

        var wait = waiting.WhenSupervisedRunsAsync(owned, "2.0.0", CancellationToken.None);

        pooled.Received(1).Ensure();
        wait.IsCompleted.Should().BeFalse();
        records.SetFinal(owned, Type, "2.0.0", InstanceStatus.Running);
        (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(new CallResult.Ok("2.0.0"));
    }

    [Fact]
    public async Task A_supervised_wait_for_a_build_the_pool_never_runs_fails_naming_what_the_pool_runs_after_its_deadline()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "1.0.0", InstanceStatus.Running);
        pooled.PoolOf(owned).Returns("pool-1");
        var time = new FakeTimeProvider();
        var waiting = Waiting(records, time);

        var wait = waiting.WhenSupervisedRunsAsync(owned, "2.0.0", CancellationToken.None);
        time.Advance(PluginInstanceManager.SupervisedRunWait);

        var failed = (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().Be(
            $"Plugin instance {owned} runs 1.0.0 in its pool, not 2.0.0, {PluginInstanceManager.SupervisedRunWait.TotalSeconds:0} seconds after the pool was asked for it; its pool supervisor carries on.");
        failed.UnsettledPoolId.Should().Be("pool-1");
    }

    [Fact]
    public async Task A_supervised_wait_for_an_instance_that_stands_faulted_appends_the_pools_fault_text()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "1.0.0", InstanceStatus.Running);
        var time = new FakeTimeProvider();
        var waiting = Waiting(records, time);
        waiting.FaultedPlugins[owned] = new StandingFault(Type, "the build was refused");

        var wait = waiting.WhenSupervisedRunsAsync(owned, "2.0.0", CancellationToken.None);
        time.Advance(PluginInstanceManager.SupervisedRunWait);

        var failed = (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeOfType<CallResult.Failed>().Subject;
        failed.Reason.Should().EndWith("its pool supervisor carries on. The pool reports: the build was refused");
    }

    [Fact]
    public async Task A_supervised_wait_for_an_instance_the_pool_is_restarting_stays_open_until_it_runs_the_target()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "2.0.0", InstanceStatus.Starting);
        var waiting = Waiting(records, new FakeTimeProvider());

        var wait = waiting.WhenSupervisedRunsAsync(owned, "2.0.0", CancellationToken.None);

        wait.IsCompleted.Should().BeFalse();
        records.SetFinal(owned, Type, "2.0.0", InstanceStatus.Running);
        (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(new CallResult.Ok("2.0.0"));
    }

    [Fact]
    public async Task A_supervised_wait_that_the_caller_cancels_answers_cancelled()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "1.0.0", InstanceStatus.Running);
        using var cancel = new CancellationTokenSource();
        var wait = Waiting(records, new FakeTimeProvider()).WhenSupervisedRunsAsync(owned, "2.0.0", cancel.Token);

        await cancel.CancelAsync();

        (await wait.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeOfType<CallResult.Cancelled>();
    }

    [Fact]
    public async Task A_supervised_wait_for_an_instance_that_is_not_running_is_not_applicable_and_does_not_nudge_the_pool()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "1.0.0", InstanceStatus.Stopped);

        var result = await Waiting(records, new FakeTimeProvider()).WhenSupervisedRunsAsync(owned, "2.0.0", CancellationToken.None);

        result.Should().BeOfType<CallResult.NotApplicable>();
        pooled.DidNotReceive().Ensure();
    }

    [Fact]
    public async Task A_supervised_wait_for_an_instance_already_at_the_target_completes_without_nudging_the_pool()
    {
        var records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
        records.SetFinal(owned, Type, "2.0.0", InstanceStatus.Running);

        var result = await Waiting(records, new FakeTimeProvider()).WhenSupervisedRunsAsync(owned, "2.0.0", CancellationToken.None);

        result.Should().Be(new CallResult.Ok("2.0.0"));
        pooled.DidNotReceive().Ensure();
    }

    [Fact]
    public async Task A_start_of_an_instance_its_pool_supervisor_runs_waits_for_its_proxy_and_loads_nothing_in_process()
    {
        pooled.WhenStartedAsync(owned, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(new PooledStart.Running());

        var result = await manager.StartInstanceWithResultAsync(owned, CancellationToken.None);

        result.Should().BeOfType<CallResult.Ok>();
        pooled.Received().Ensure();
        ((IPluginFaultSnapshot)manager).StandingFaults().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_whose_proxy_does_not_appear_within_its_deadline_fails_as_unconfirmed()
    {
        pooled.WhenStartedAsync(owned, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(new PooledStart.Unconfirmed());

        var start = () => manager.StartInstanceAsync(owned, CancellationToken.None);

        (await manager.StartInstanceWithResultAsync(owned, CancellationToken.None)).Should().BeOfType<CallResult.Failed>();
        await start.Should().ThrowAsync<PluginOperationUnconfirmedException>();
    }

    [Fact]
    public async Task A_start_that_fails_in_its_pool_fails_with_the_fault_of_the_pool_and_is_not_unconfirmed()
    {
        var fault = new Reeve.PluginHost.Grains.Fault(InstanceFaults.StartFailed, "The plugin threw on start.", new Dictionary<string, string>());
        pooled.WhenStartedAsync(owned, Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(new PooledStart.Failed(fault));

        var result = await manager.StartInstanceWithResultAsync(owned, CancellationToken.None);
        var start = () => manager.StartInstanceAsync(owned, CancellationToken.None);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Be("The plugin threw on start.");
        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Should().NotBeOfType<PluginOperationUnconfirmedException>();
    }

    [Fact]
    public async Task A_reload_and_a_restart_of_a_supervised_instance_are_an_operate_reload_and_an_accepted_one_answers_ok()
    {
        Answers(PoolOperationKind.Reload, new PoolOperation.Accepted());

        var reload = await manager.ReloadPluginInstanceWithResultAsync(owned, CancellationToken.None);
        var restart = await manager.RestartInstanceWithResultAsync(owned, CancellationToken.None);

        reload.Should().BeOfType<CallResult.Ok>();
        restart.Should().BeOfType<CallResult.Ok>();
        await pooled.Received(2).OperateAsync(owned, PoolOperationKind.Reload, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_reload_the_supervisor_refuses_as_not_running_throws_the_not_running_exception_of_today()
    {
        Answers(PoolOperationKind.Reload, new PoolOperation.Refused(OperatorCodes.NotRunning, "Plugin instance is not running. Check its health for the reason."));

        var reload = () => manager.ReloadPluginInstanceAsync(owned, CancellationToken.None);

        await reload.Should().ThrowAsync<PluginInstanceNotRunningException>();
    }

    [Fact]
    public async Task A_reload_the_supervisor_refuses_for_another_reason_throws_it_with_the_text_of_the_refusal()
    {
        Answers(PoolOperationKind.Reload, new PoolOperation.Refused("instance_start_failed", "The start failed."));

        var reload = () => manager.ReloadPluginInstanceAsync(owned, CancellationToken.None);

        (await reload.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("The start failed.");
    }

    [Fact]
    public async Task A_reload_the_pool_does_not_answer_in_time_throws_the_unconfirmed_exception_and_not_a_refusal()
    {
        Answers(PoolOperationKind.Reload, new PoolOperation.Unconfirmed("The pool did not answer."));

        var reload = () => manager.ReloadPluginInstanceAsync(owned, CancellationToken.None);

        await reload.Should().ThrowAsync<PluginOperationUnconfirmedException>();
    }

    [Fact]
    public async Task A_stop_of_a_supervised_instance_is_an_operate_stop_and_answers_stopped_only_when_the_supervisor_confirmed_it()
    {
        Answers(PoolOperationKind.Stop, new PoolOperation.Accepted());

        var stop = await manager.StopInstanceWithResultAsync(owned, CancellationToken.None);

        stop.Should().BeOfType<CallResult.Stopped>();
    }

    [Fact]
    public async Task A_stop_the_supervisor_did_not_confirm_fails_to_stop_so_that_a_delete_does_not_tear_down()
    {
        Answers(PoolOperationKind.Stop, new PoolOperation.Unconfirmed("The instance still runs."));

        var result = await manager.StopInstanceWithResultAsync(owned, CancellationToken.None);
        var stop = () => manager.StopInstanceAsync(owned, CancellationToken.None);

        result.Should().BeOfType<CallResult.FailedToStop>();
        await stop.Should().ThrowAsync<PluginOperationUnconfirmedException>();
    }

    [Fact]
    public async Task A_stop_or_a_reload_toward_a_pool_this_replica_cannot_reach_fails_as_unreachable_and_not_as_unconfirmed()
    {
        Answers(PoolOperationKind.Stop, new PoolOperation.Unreachable("The pool is not connected to this replica, so nothing was sent."));
        Answers(PoolOperationKind.Reload, new PoolOperation.Unreachable("The pool is not connected to this replica, so nothing was sent."));

        var stop = () => manager.StopInstanceAsync(owned, CancellationToken.None);
        var reload = () => manager.ReloadPluginInstanceAsync(owned, CancellationToken.None);

        await stop.Should().ThrowAsync<PluginPoolUnreachableException>();
        await reload.Should().ThrowAsync<PluginPoolUnreachableException>();
    }

    [Fact]
    public async Task A_stop_the_supervisor_refuses_is_a_stop_that_did_not_finish_and_not_an_error_nobody_maps()
    {
        Answers(PoolOperationKind.Stop, new PoolOperation.Refused("instance_lifecycle_timeout", "A step did not finish."));

        var stop = () => manager.StopInstanceAsync(owned, CancellationToken.None);

        await stop.Should().ThrowAsync<PluginOperationUnconfirmedException>();
    }

    [Fact]
    public async Task A_reload_of_an_instance_that_runs_in_no_pool_is_a_refusal_the_api_answers_as_409()
    {
        Answers(PoolOperationKind.Reload, new PoolOperation.NotPlaced("The plugin instance runs in no pool."));

        var reload = () => manager.ReloadPluginInstanceAsync(owned, CancellationToken.None);

        await reload.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_stop_of_an_instance_that_runs_in_no_pool_answers_stopped()
    {
        Answers(PoolOperationKind.Stop, new PoolOperation.NotPlaced("The plugin instance runs in no pool."));

        (await manager.StopInstanceWithResultAsync(owned, CancellationToken.None)).Should().BeOfType<CallResult.Stopped>();
    }

    [Fact]
    public void An_instance_is_supervised_when_its_pool_supervisor_owns_it()
    {
        manager.IsSupervised(owned).Should().BeTrue();
        manager.IsSupervised(foreign).Should().BeFalse();
    }

    [Fact]
    public void The_recovery_sweep_never_selects_an_instance_the_supervisor_owns()
    {
        var selected = manager.SelectInstancesNeedingRecovery([(owned, Type), (foreign, Type)]);

        selected.Should().Equal(foreign);
    }

    [Fact]
    public void An_instance_is_running_when_its_pool_observation_says_so_and_its_health_is_the_observed_one()
    {
        pooled.IsRunning(owned).Returns(true);
        var observed = new PluginHealthReport(PluginHealthStatus.Degraded, "slow", DateTimeOffset.UnixEpoch);
        pooled.HealthOf(owned).Returns(observed);

        manager.IsInstanceRunning(owned).Should().BeTrue();
        manager.GetHealth(owned).Should().Be(observed);
    }

    [Fact]
    public void A_replica_that_reset_its_recovery_back_offs_after_a_grant_change_resets_the_pool_back_offs_too()
    {
        ((IRunningPluginGrants)manager).ResetRecoveryBackoffs();

        pooled.Received(1).ResetBackoffs();
    }

    [Fact]
    public void The_pools_running_instances_are_listed_with_their_pool_beside_the_in_process_ones()
    {
        pooled.Running().Returns([(owned, Type, "pool-a")]);

        ((IRunningPluginPools)manager).RunningPools().Should().ContainKey(owned).WhoseValue.Should().Be("pool-a");
    }
}
