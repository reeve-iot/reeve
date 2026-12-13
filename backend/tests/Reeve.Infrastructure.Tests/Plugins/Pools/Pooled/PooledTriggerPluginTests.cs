using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledTriggerPluginTests
{
    private static readonly TimeSpan Guard = PooledTriggerRig.Guard;

    private static Task StartAsync(ITriggerPlugin plugin, PooledTriggerRig rig, CancellationToken cancellationToken = default) =>
        plugin.StartAsync(rig.NewContext(), cancellationToken).WaitAsync(Guard, TestContext.Current.CancellationToken);

    private static async Task ReplaceReplicaAsync(PooledTriggerRig rig, int launchNumber)
    {
        await rig.Scopes.PassGraceAsync();
        await rig.Scopes.ConnectNewPoolAsync(launchNumber);
    }

    private static async Task RelaunchLaunchedReplicaAsync(PooledTriggerRig rig, int launchNumber)
    {
        await rig.Scopes.Time.WaitForTimerAsync(TimeSpan.FromSeconds(1), 1);
        rig.Scopes.Time.Advance(TimeSpan.FromSeconds(1));
        await rig.Scopes.PublishAsync(launchNumber);
    }

    private static async Task LoseAndUnbindAsync(PooledTriggerRig rig)
    {
        await rig.Scopes.LosePoolAsync();
        await rig.Scopes.PassGraceAsync();
        rig.Scopes.Bindings.UnbindReplica(rig.Scopes.Replica.ReplicaId);
    }

    [Fact]
    public async Task Create_opens_nothing_and_start_opens_one_scope_for_the_trigger_id_with_logger_only_host_services()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();

        var plugin = rig.NewPlugin(triggerId);
        rig.Scopes.Opened.Should().BeEmpty();
        await StartAsync(plugin, rig);

        var opened = rig.Scopes.Opened.Should().ContainSingle().Subject;
        opened.SubjectId.Should().Be(triggerId);
        opened.Grant.PluginTypeId.Should().Be(ScopeRig.TypeId);
        opened.Grant.AssemblyPath.Should().Be(FakeFileLists.EntryInBuild);
        rig.Scopes.FileLists.Asked.Should().ContainSingle().Which.Should().Be(rig.Owner.AssemblyPath);
        opened.Grant.Facades.Should().BeEmpty();
        opened.Grant.Egress.Should().BeNull();
        opened.Grant.GrantedPermissions.Should().BeEmpty();
        var host = rig.Scopes.Bindings.Find(opened.BindingId, rig.Scopes.Replica.ReplicaId)!.HostServices;
        host.TryGet<IDeviceReadAccess>().Should().BeNull();
        host.Logger.LogInformation("trigger scope probe");
        rig.Scopes.Logs.Categorized.Should().Contain(entry =>
            entry.Category == "WorkflowTrigger." + ScopeRig.TypeId && entry.Message.Contains("trigger scope probe"));
    }

    [Fact]
    public async Task The_arm_carries_the_decrypted_configuration_and_the_owner()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var plugin = rig.NewPlugin(triggerId);

        await plugin.StartAsync(rig.NewContext(ownerId), CancellationToken.None).WaitAsync(Guard);

        var (request, bindingId) = rig.Armed.Should().ContainSingle().Subject;
        request.TriggerTypeId.Should().Be(PooledTriggerRig.TriggerTypeId);
        request.OwnerUserId.Should().Be(ownerId);
        request.Config.Should().BeEquivalentTo(PooledTriggerRig.Config(triggerId));
        bindingId.Should().Be(rig.Scopes.Opened.Single().BindingId);
        var options = rig.Scopes.Calls.OptionsOf(TriggerTargets.Arm).Should().ContainSingle().Subject;
        options.Deadline.Should().Be(PoolDeadlines.Call);
        options.Owner.Should().Be(PoolOwners.Type(ScopeRig.TypeId));
        options.Class.Should().Be(PoolCallClass.Normal);
    }

    [Fact]
    public async Task A_fire_that_arrives_before_the_arm_answered_reaches_the_runner_s_context()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        rig.OnArm = async (_, bindingId, _) =>
            await rig.FireAsync(bindingId, triggerId, "early", new Dictionary<string, JsonElement> { ["n"] = JsonSerializer.SerializeToElement(1) });
        var plugin = rig.NewPlugin(triggerId);

        await StartAsync(plugin, rig);

        var fire = rig.Fires.Should().ContainSingle().Subject;
        fire.Key.Should().Be("early");
        fire.Payload.Should().ContainKey("n");
    }

    [Fact]
    public async Task A_start_without_a_published_replica_fails_at_once_and_a_sync_is_requested_when_one_is_published()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        await rig.Scopes.LosePoolAsync();

        var plugins = Enumerable.Range(0, 3).Select(_ => rig.NewPlugin(Guid.NewGuid())).ToList();
        foreach (var plugin in plugins)
        {
            var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));
            failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        }

        rig.Scopes.Opened.Should().BeEmpty();
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        foreach (var plugin in plugins)
        {
            await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
        }

        await ReplaceReplicaAsync(rig, 2);

        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
        rig.Scopes.ReplicaWaits.Waits.Should().Be(1, "three failed starts share one waiter");
    }

    [Fact]
    public async Task A_failed_arm_closes_its_scope_and_leaves_no_arm()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        PooledBinding? binding = null;
        rig.OnArm = (_, bindingId, _) =>
        {
            binding = rig.Scopes.Bindings.Find(bindingId, rig.Scopes.Replica.ReplicaId);
            throw new PoolCallException("plugin_failed", "The fixture refuses to arm.");
        };
        var plugin = rig.NewPlugin(triggerId);

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));

        failure.Code.Should().Be("plugin_failed");
        await rig.Scopes.WaitForClosedAsync(1);
        rig.Scopes.Closed.Single().BindingId.Should().Be(rig.Scopes.Opened.Single().BindingId);
        binding.Should().NotBeNull();
        rig.Scopes.Arms.Find(binding!).Should().BeNull();
    }

    [Fact]
    public async Task A_start_cancelled_at_the_runner_s_bound_cancels_the_arm_call()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnArm = async (_, _, cancellationToken) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        };
        var plugin = rig.NewPlugin(Guid.NewGuid());
        using var bound = new CancellationTokenSource();

        var starting = StartAsync(plugin, rig, bound.Token);
        await entered.Task.WaitAsync(Guard);
        await bound.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
        await cancelled.Task.WaitAsync(Guard);
        await rig.Scopes.WaitForClosedAsync(1);
    }

    [Fact]
    public async Task An_arm_the_pool_answered_after_the_runner_gave_up_is_closed_and_runs_nothing()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PooledBinding? binding = null;
        rig.OnArm = async (_, bindingId, teardown) =>
        {
            binding = rig.Scopes.Bindings.Find(bindingId, rig.Scopes.Replica.ReplicaId);
            entered.TrySetResult();
            await answer.Task.WaitAsync(teardown);
        };
        var plugin = rig.NewPlugin(triggerId);
        using var bound = new CancellationTokenSource();

        try
        {
            var starting = StartAsync(plugin, rig, bound.Token);
            await entered.Task.WaitAsync(Guard);
            await bound.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting);
            await rig.Scopes.WaitForClosedAsync(1);
        }
        finally
        {
            answer.TrySetResult();
        }

        await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
        rig.Scopes.Closed.Should().ContainSingle().Which.BindingId.Should().Be(rig.Armed.Single().BindingId);
        rig.Scopes.Arms.Find(binding!).Should().BeNull();
        var late = () => rig.FireAsync(rig.Armed.Single().BindingId, triggerId, "late", null);
        (await late.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.InstanceUnknown);
        rig.Fires.Should().BeEmpty();
    }

    [Fact]
    public async Task Stop_marks_the_arm_before_it_calls_the_pool()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var triggerId = Guid.NewGuid();
        JsonElement answer = default;
        rig.OnStop = async (bindingId, _) => answer = await rig.FireAsync(bindingId, triggerId, "during-stop", null);
        var plugin = rig.NewPlugin(triggerId);
        await StartAsync(plugin, rig);

        await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);

        rig.Stopped.Should().ContainSingle().Which.Should().Be(rig.Scopes.Opened.Single().BindingId);
        rig.Fires.Should().BeEmpty("a fire after the stop began is dropped");
        answer.ValueKind.Should().NotBe(JsonValueKind.Undefined, "the fire was answered as a success");
        var options = rig.Scopes.Calls.OptionsOf(TriggerTargets.Stop).Should().ContainSingle().Subject;
        options.Deadline.Should().Be(PooledDeadlines.Over(PluginLifecycleCall.Budget));
        options.Owner.Should().Be(PoolOwners.Type(ScopeRig.TypeId));
    }

    [Fact]
    public async Task Dispose_awaits_the_scope_s_close()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnClose = (_, _) => held.Task;
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);

        var disposing = plugin.DisposeAsync().AsTask();
        try
        {
            await rig.Scopes.WaitForClosedAsync(1);
            disposing.IsCompleted.Should().BeFalse();
        }
        finally
        {
            held.TrySetResult();
        }

        await disposing.WaitAsync(Guard);
        rig.Scopes.Closed.Should().ContainSingle();
    }

    [Fact]
    public async Task Stop_and_dispose_of_a_lost_arm_send_nothing_and_log_nothing()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);
        await LoseAndUnbindAsync(rig);
        var calls = rig.Scopes.Calls;
        var sentBefore = calls.Targets.Count;
        var loggedBefore = TriggerLogs(rig).Count;

        await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);
        await plugin.DisposeAsync().AsTask().WaitAsync(Guard);

        ((ILosableTrigger)plugin).IsLost.Should().BeTrue();
        calls.Targets.Count.Should().Be(sentBefore);
        TriggerLogs(rig).Count.Should().Be(loggedBefore);
    }

    [Fact]
    public async Task A_trigger_whose_scope_no_longer_runs_is_lost_although_its_binding_did_not_end()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);
        ((ILosableTrigger)plugin).IsLost.Should().BeFalse();

        await rig.Scopes.LosePoolAsync();

        ((ILosableTrigger)plugin).IsLost.Should().BeTrue();
        await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
    }

    [Fact]
    public async Task A_stop_after_the_replica_was_unpublished_and_before_the_unbind_is_local()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);
        await rig.Scopes.LosePoolAsync();
        var calls = rig.Scopes.Calls;
        var sentBefore = calls.Targets.Count;
        var loggedBefore = TriggerLogs(rig).Count;

        await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);
        await plugin.DisposeAsync().AsTask().WaitAsync(Guard);

        calls.Targets.Count.Should().Be(sentBefore);
        rig.Scopes.Closed.Should().BeEmpty();
        TriggerLogs(rig).Count.Should().Be(loggedBefore);
    }

    [Fact]
    public async Task Dispose_after_a_failed_arm_awaits_the_close_that_the_failure_started()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Scopes.OnClose = (_, _) => held.Task;
        rig.OnArm = (_, _, _) => throw new PoolCallException("plugin_failed", "The fixture refuses to arm.");
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));
        var disposing = plugin.DisposeAsync().AsTask();
        try
        {
            await rig.Scopes.WaitForClosedAsync(1);
            disposing.IsCompleted.Should().BeFalse();
        }
        finally
        {
            held.TrySetResult();
        }

        await disposing.WaitAsync(Guard);
        rig.Scopes.Closed.Should().ContainSingle();
    }

    [Fact]
    public async Task A_lost_replica_marks_its_arms_lost_and_one_sync_is_requested_after_the_relaunch()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        var first = rig.NewPlugin(Guid.NewGuid());
        var second = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(first, rig);
        await StartAsync(second, rig);
        ((ILosableTrigger)first).IsLost.Should().BeFalse();

        await LoseAndUnbindAsync(rig);

        ((ILosableTrigger)first).IsLost.Should().BeTrue();
        ((ILosableTrigger)second).IsLost.Should().BeTrue();
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        await ReplaceReplicaAsync(rig, 2);
        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
        rig.Scopes.ReplicaWaits.Waits.Should().Be(1, "two lost arms share one waiter");
        await first.DisposeAsync().AsTask().WaitAsync(Guard);
        await second.DisposeAsync().AsTask().WaitAsync(Guard);
    }

    [Fact]
    public async Task The_ended_callback_returns_before_the_wait_for_a_replica()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);
        await rig.Scopes.LosePoolAsync();
        await rig.Scopes.PassGraceAsync();

        await Task.Run(() => rig.Scopes.Bindings.UnbindReplica(rig.Scopes.Replica.ReplicaId)).WaitAsync(Guard);

        ((ILosableTrigger)plugin).IsLost.Should().BeTrue();
        await plugin.DisposeAsync().AsTask().WaitAsync(Guard);
    }

    [Fact]
    public async Task A_normal_stop_and_dispose_do_not_mark_the_arm_lost()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);

        await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);
        await plugin.DisposeAsync().AsTask().WaitAsync(Guard);

        ((ILosableTrigger)plugin).IsLost.Should().BeFalse();
    }

    [Fact]
    public async Task A_start_that_loses_the_pool_during_the_arm_asks_for_a_sync_when_a_replica_is_published()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        rig.OnArm = async (_, _, teardown) =>
        {
            await rig.Scopes.LosePoolAsync();
            await Task.Delay(Timeout.Infinite, teardown);
        };
        var plugin = rig.NewPlugin(Guid.NewGuid());

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        await ReplaceReplicaAsync(rig, 2);
        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_start_whose_pool_died_during_the_open_asks_for_a_sync_when_a_replica_is_published()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        rig.Scopes.OnOpen = async (_, _) => await rig.Scopes.LosePoolAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        await rig.Scopes.PassGraceAsync();
        rig.Scopes.Bindings.UnbindReplica(rig.Scopes.Replica.ReplicaId);
        await rig.Scopes.ConnectNewPoolAsync(2);
        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_stop_whose_pool_died_during_the_call_is_swallowed()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        rig.OnStop = async (_, teardown) =>
        {
            await rig.Scopes.LosePoolAsync();
            await Task.Delay(Timeout.Infinite, teardown);
        };
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(plugin, rig);

        await plugin.StopAsync(CancellationToken.None).WaitAsync(Guard);

        rig.Stopped.Should().ContainSingle();
    }

    [Fact]
    public async Task The_replica_waiter_ends_at_host_stop_and_requests_no_sync()
    {
        await using var rig = await PooledTriggerRig.StartAsync(ScopeSource.Launched);
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        await rig.Scopes.LoseReplicaAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);

        rig.Scopes.Lifetime.Stop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Scopes.ReplicaWaits.Returned.Single().WaitAsync(Guard));
        await RelaunchLaunchedReplicaAsync(rig, 2);

        requests.TryTake().Should().BeFalse();
    }

    [Fact]
    public async Task The_replica_waiter_ends_at_host_stop_and_a_pool_that_connects_after_it_is_refused_and_requests_no_sync()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        await rig.Scopes.LosePoolAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid());
        await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);

        rig.Scopes.Lifetime.Stop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Scopes.ReplicaWaits.Returned.Single().WaitAsync(Guard));
        var refused = () => rig.Scopes.ConnectNewPoolAsync(2);

        (await refused.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(PoolRefusals.BackendStopping);
        requests.TryTake().Should().BeFalse();
    }

    private static List<(string Category, LogLevel Level, string Message)> TriggerLogs(PooledTriggerRig rig) =>
        rig.Scopes.Logs.Categorized
            .Where(entry => entry.Category.Contains("Pooled", StringComparison.Ordinal) || entry.Category.StartsWith("WorkflowTrigger.", StringComparison.Ordinal))
            .ToList();

    private const string SecondPool = "second";

    private const string SecondType = "scope.fixture.second";

    private static async Task FailStartAsync(PooledTriggerRig rig, string pluginTypeId)
    {
        await Task.Yield();
        var plugin = rig.NewPlugin(Guid.NewGuid(), pluginTypeId);
        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(plugin, rig));
        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_start_of_a_type_in_the_second_pool_fails_at_once_while_only_default_is_published_and_one_sync_follows_that_pools_publish_only()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var second = rig.Scopes.AddPool(SecondPool);
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();

        await FailStartAsync(rig, SecondType);
        rig.Scopes.Opened.Should().BeEmpty();
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        await rig.Scopes.LosePoolAsync();
        await ReplaceReplicaAsync(rig, 2);
        requests.TryTake().Should().BeFalse("the default pool is not the pool the start waits for");
        await second.PublishAsync();

        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
        requests.TryTake().Should().BeFalse("one waiter asks for one sync");
        rig.Scopes.ReplicaWaits.ReturnedFor(SecondPool).Should().ContainSingle();
        rig.Scopes.ReplicaWaits.ReturnedFor(PoolIds.Default).Should().BeEmpty();
    }

    [Fact]
    public async Task A_trigger_whose_pool_went_away_between_the_check_and_the_open_is_armed_again_at_the_publish()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var first = rig.Scopes.AddPool(SecondPool);
        await first.PublishAsync();
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        var seen = rig.Scopes.Replicas.TryGetLocal(SecondPool)!;
        await first.LoseAsync();
        var plugin = rig.NewPlugin(Guid.NewGuid(), SecondType, new StaleReplicas(rig.Scopes.Replicas, SecondPool, seen));

        var starting = StartAsync(plugin, rig);

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => starting);
        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        requests.TryTake().Should().BeFalse("the pool is not published yet");
        await first.PassGraceAsync();
        await rig.Scopes.AddPool(SecondPool).PublishAsync();

        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
        rig.Scopes.ReplicaWaits.ReturnedFor(SecondPool).Should().ContainSingle();
    }

    [Fact]
    public async Task A_start_in_the_default_pool_that_is_away_carries_the_pool_and_the_words_not_running()
    {
        await using var rig = await PooledTriggerRig.StartAsync(ScopeSource.Launched);
        await rig.Scopes.LoseReplicaAsync();

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(rig.NewPlugin(Guid.NewGuid()), rig));

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
        failure.Absence.Should().Be(PoolFailures.NotRunningWords);
    }

    [Fact]
    public async Task A_start_in_the_default_pool_that_is_away_carries_the_pool_and_the_words_not_connected()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        await rig.Scopes.LosePoolAsync();

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(rig.NewPlugin(Guid.NewGuid()), rig));

        failure.Code.Should().Be(PoolCallCodes.SessionEnded);
        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
        failure.Absence.Should().Be(PoolFailures.NotConnectedWords);
    }

    [Fact]
    public async Task A_start_whose_verification_ended_with_the_default_pool_carries_the_pool_and_the_words_not_running()
    {
        await using var rig = await PooledTriggerRig.StartAsync(ScopeSource.Launched);
        rig.Scopes.Verification.FailWith(TestPoolLaunches.ChildFailures().PoolEndedDuringVerification(ScopeRig.TypeId, PoolIds.Default));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(rig.NewPlugin(Guid.NewGuid()), rig));

        failure.UnsettledPoolId.Should().Be(PoolIds.Default);
        failure.Absence.Should().Be(PoolFailures.NotRunningWords);
    }

    [Fact]
    public async Task An_open_that_finds_the_session_gone_as_not_pool_host_after_the_check_rethrows_it_and_starts_no_waiter()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        rig.Scopes.AddPool(SecondPool);
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        var text = "The plugin type 'scope.fixture' runs in the pool 'default', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).";
        var scopes = Substitute.For<IPooledScopes>();
        scopes.OpenAsync(Arg.Any<PooledScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PooledScope>>(_ => throw PooledCallFailures.NotPoolHost(new PoolHostRefusal(text)));

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(rig.NewPluginOver(Guid.NewGuid(), scopes), rig));
        await FailStartAsync(rig, SecondType);
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);

        failure.Code.Should().Be("not_pool_host");
        failure.Message.Should().Be(text);
        rig.Scopes.ReplicaWaits.ReturnedFor(PoolIds.Default).Should().BeEmpty("the refusal waits for no session; the host elsewhere runs the trigger");
        rig.Scopes.ReplicaWaits.Waits.Should().Be(1);
    }

    [Fact]
    public async Task A_start_on_a_replica_that_does_not_host_the_pool_fails_as_not_pool_host_and_starts_no_waiter()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        rig.Scopes.AddPool(SecondPool);
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        await rig.Scopes.LosePoolAsync();
        rig.Scopes.Refusals.RefusingPool(PoolIds.Default, "The plugin type 'scope.fixture' runs in the pool 'default', hosted by replica 'reeve-1'.");

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(rig.NewPlugin(Guid.NewGuid()), rig));
        await FailStartAsync(rig, SecondType);
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);

        failure.Code.Should().Be("not_pool_host");
        failure.Message.Should().Be("The plugin type 'scope.fixture' runs in the pool 'default', hosted by replica 'reeve-1'.");
        rig.Scopes.ReplicaWaits.ReturnedFor(PoolIds.Default).Should().BeEmpty();
        rig.Scopes.ReplicaWaits.Waits.Should().Be(1);
    }

    [Fact]
    public async Task A_start_of_a_type_in_the_default_pool_whose_verification_met_no_pool_fails_with_it_and_is_not_armed_again()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var second = rig.Scopes.AddPool(SecondPool);
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        rig.Scopes.Verification.FailWith(rig.Scopes.Failures.PoolNotRunningForVerification(ScopeRig.TypeId, PoolIds.Default, rig.Scopes.Failures.PoolEndedReason(PoolIds.Default)));
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();

        var failure = await Assert.ThrowsAsync<PooledPluginCallException>(() => StartAsync(rig.NewPlugin(Guid.NewGuid()), rig));
        failure.Code.Should().Be(PluginCallCodes.PoolNotRunning);
        failure.VerificationProblem.Should().NotBeNull();
        await FailStartAsync(rig, SecondType);
        await rig.Scopes.ReplicaWaits.WaitedAsync(1);
        await second.PublishAsync();

        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
        requests.TryTake().Should().BeFalse("only the second pool was awaited");
        rig.Scopes.ReplicaWaits.ReturnedFor(SecondPool).Should().ContainSingle();
        rig.Scopes.ReplicaWaits.ReturnedFor(PoolIds.Default).Should().BeEmpty();
    }

    [Fact]
    public async Task Three_failed_starts_for_two_pools_leave_two_waiters()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var second = rig.Scopes.AddPool(SecondPool);
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        await rig.Scopes.LosePoolAsync();

        await FailStartAsync(rig, ScopeRig.TypeId);
        await FailStartAsync(rig, SecondType);
        await FailStartAsync(rig, ScopeRig.TypeId);

        await rig.Scopes.ReplicaWaits.WaitedAsync(2);
        rig.Scopes.ReplicaWaits.Waits.Should().Be(2);
        rig.Scopes.ReplicaWaits.ReturnedFor(PoolIds.Default).Should().ContainSingle();
        rig.Scopes.ReplicaWaits.ReturnedFor(SecondPool).Should().ContainSingle();
        await second.PublishAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_starts_of_two_pools_whose_second_waiter_registers_with_the_directory_while_the_second_pool_publishes_leave_one_sync_and_the_default_waiter_pending(
        bool registrationBeforeThePublishCompletes)
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var second = rig.Scopes.AddPool(SecondPool);
        rig.Scopes.Assignments.Assign(SecondType, SecondPool);
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        await rig.Scopes.LosePoolAsync();
        var releaseSecond = rig.Scopes.ReplicaWaits.HoldWaitsFor(SecondPool);

        await Task.WhenAll(
            FailStartAsync(rig, ScopeRig.TypeId),
            FailStartAsync(rig, SecondType),
            FailStartAsync(rig, ScopeRig.TypeId));
        await rig.Scopes.ReplicaWaits.WaitedAsync(2);

        var publish = second.PublishAsync();
        if (registrationBeforeThePublishCompletes)
        {
            releaseSecond();
            await publish;
        }
        else
        {
            await publish;
            releaseSecond();
        }

        var secondWaiter = rig.Scopes.ReplicaWaits.ReturnedFor(SecondPool).Should().ContainSingle().Subject;
        (await secondWaiter.WaitAsync(Guard)).PoolId.Should().Be(SecondPool);
        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue();
        requests.TryTake().Should().BeFalse("only the second pool's waiter completed");
        rig.Scopes.ReplicaWaits.Waits.Should().Be(2, "the second start of the default pool joined its waiter");
        var defaultWaiter = rig.Scopes.ReplicaWaits.ReturnedFor(PoolIds.Default).Should().ContainSingle().Subject;
        defaultWaiter.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task A_trigger_arm_open_in_default_whose_type_moved_is_lost_after_the_misplaced_scopes_ended_and_is_armed_again_in_the_second_pool_by_the_next_sync()
    {
        await using var rig = await PooledTriggerRig.StartAsync();
        var second = rig.Scopes.AddPool(SecondPool);
        await second.PublishAsync();
        using var requests = rig.Scopes.Reloader.SubscribeSyncRequests();
        var arm = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(arm, rig);
        ((ILosableTrigger)arm).IsLost.Should().BeFalse();
        rig.Scopes.Assignments.Assign(ScopeRig.TypeId, SecondPool);

        var ended = await rig.Scopes.Scopes.EndMisplacedAsync(CancellationToken.None).WaitAsync(Guard);

        ended.Should().Be(1);
        ((ILosableTrigger)arm).IsLost.Should().BeTrue();
        (await requests.WaitAsync(Guard, CancellationToken.None)).Should().BeTrue("the lost arm asks for a sync, and the pool it waits for is published");
        var replacement = rig.NewPlugin(Guid.NewGuid());
        await StartAsync(replacement, rig);
        ((ILosableTrigger)replacement).IsLost.Should().BeFalse();
        rig.Scopes.OpenedIn.Select(entry => entry.PoolId).Should().Equal(PoolIds.Default, SecondPool);
        rig.Armed.Should().HaveCount(2);
    }
}
