using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginManagementServiceReloadForwardTests : IDisposable
{
    private const string ModelOnly = "Host=model-only;Database=model-only";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly RemotePluginRig rig = new();
    private readonly Guid actor = Guid.NewGuid();
    private readonly Guid instanceId;
    private readonly Side sender;
    private readonly Side host;
    private readonly PooledRemotePlugin remote;
    private readonly List<string> relayTargets = [];

    public PluginManagementServiceReloadForwardTests()
    {
        instanceId = rig.Forward.InstanceId;
        remote = rig.Plugin;
        sender = new Side("reeve-sender", instanceId);
        host = new Side("reeve-host", instanceId);
        sender.Manager.GetPlugin(instanceId).Returns(remote);
        host.Manager.IsInstanceRunning(instanceId).Returns(true);
        host.Manager.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());
        host.Manager.GetPluginIncarnation(instanceId).Returns(new PluginIncarnation(rig.Forward.Plugin, PoolForwardRig.Incarnation));
        host.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, "plugin.test"));
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var scopes = new ServiceCollection().AddScoped(_ => host.Service).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var lifetime = Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(host.Stopping.Token);
        var hostTarget = new InstanceReloadHostTarget(scopes, new Lazy<IPluginInstanceManager>(host.Manager), lifetime);
        var previewTarget = new ReloadPreviewHostTarget(new Lazy<IPluginInstanceManager>(host.Manager), host.Changes);
        rig.Forward.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => (call.Arg<PoolForwardRequest>().Target == PoolForwardTargets.ReloadPreviewRead ? (IForwardHostTargets)previewTarget : hostTarget)
                .RunAsync(call.Arg<PoolForwardRequest>(), call.Arg<CancellationToken>()));
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                relayTargets.Add(PoolForwardWire.ReadRequest(call.ArgAt<string>(2)).Target);
                return (Reeve.Application.Abstractions.OwnerAnswer)new Reeve.Application.Abstractions.OwnerAnswer.Ran(
                    await rig.Forward.Host.HandleAsync(call.ArgAt<string>(2), call.ArgAt<CancellationToken>(4)));
            });
    }

    public void Dispose()
    {
        sender.Dispose();
        host.Dispose();
    }

    private void RelayOutcome(Reeve.Application.Abstractions.OwnerAnswer outcome) =>
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(outcome);

    private Task<PluginReloadResponse> ReloadAtSenderAsync(CancellationToken cancellationToken = default) =>
        sender.Service.ReloadInstanceAsync(actor, instanceId, cancellationToken).WaitAsync(Guard);

    private static string[] Actions(IAuditWriter writer) =>
        [.. writer.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<Reeve.Application.Auditing.AuditEntry>().Select(entry => entry.Action)];

    [Fact]
    public async Task A_reload_of_an_instance_a_pool_elsewhere_runs_is_run_at_the_host_and_answered_with_the_response_of_the_host()
    {
        var response = await ReloadAtSenderAsync();

        (response.InstanceId, response.PluginTypeId, response.ReplicaId).Should().Be((instanceId, "plugin.test", "reeve-host"));
        response.Message.Should().Be(PluginReloadMessages.MultiReplicaNote);
        relayTargets.Should().Equal(PoolForwardTargets.InstanceReload);
        await host.Manager.Received(1).ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        await sender.Manager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceAsync(default, default);
    }

    [Fact]
    public async Task The_audits_of_a_forwarded_reload_are_written_once_at_the_host_and_none_at_the_sender()
    {
        await ReloadAtSenderAsync();

        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.completed");
        Actions(sender.Audit).Should().BeEmpty();
    }

    [Fact]
    public async Task The_actor_travels_to_the_host_which_checks_the_permission_again()
    {
        await ReloadAtSenderAsync();

        await sender.Authorization.Received(1).EnsurePermissionAsync(actor, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await host.Authorization.Received(1).EnsurePermissionAsync(actor, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_forward_carries_the_reload_bound_as_its_deadline()
    {
        string? payload = null;
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                payload = call.ArgAt<string>(2);
                return Task.FromResult<Reeve.Application.Abstractions.OwnerAnswer>(new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NotTaken));
            });

        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        PoolForwardWire.ReadRequest(payload!).DeadlineMilliseconds.Should().Be((long)PoolForwardBudget.Reload.TotalMilliseconds);
    }

    [Fact]
    public async Task A_remote_instance_is_not_forwarded_before_the_permission_the_row_and_the_deleting_state_are_checked()
    {
        sender.Authorization.EnsurePermissionAsync(actor, Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new PermissionDeniedException("integrations.manage"));
        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<UnauthorizedAccessException>();
        sender.Authorization.EnsurePermissionAsync(actor, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        sender.RemoveRow();
        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceNotFoundException>();

        sender.RestoreRow(deleting: true);
        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceDeletingException>();

        relayTargets.Should().BeEmpty();
        Actions(sender.Audit).Should().BeEmpty();
    }

    [Fact]
    public async Task A_local_copy_wins_and_is_reloaded_here_with_its_audits_and_no_forward()
    {
        var local = Substitute.For<IReevePlugin>();
        sender.Manager.GetPlugin(instanceId).Returns(local);
        sender.Manager.IsInstanceRunning(instanceId).Returns(true);
        sender.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, null, "plugin.test"));

        var response = await ReloadAtSenderAsync();

        response.ReplicaId.Should().Be("reeve-sender");
        relayTargets.Should().BeEmpty();
        Actions(sender.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.completed");
    }

    [Fact]
    public async Task An_instance_without_a_host_known_keeps_the_local_path_and_its_refusal()
    {
        sender.Manager.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        sender.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.FromException(new PluginInstanceNotRunningException(instanceId)));
        sender.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Faulted, "refused", null, 0, "refused", null, "plugin.test"));

        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceNotReloadableException>();

        relayTargets.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_that_finds_the_instance_not_running_answers_gone_and_runs_and_audits_nothing()
    {
        host.Manager.IsInstanceRunning(instanceId).Returns(false);

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        thrown.Which.ErrorCode.Should().Be(PoolForwardCodes.Gone);
        await host.Manager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceAsync(default, default);
        Actions(host.Audit).Should().BeEmpty();
        relayTargets.Should().Equal(PoolForwardTargets.InstanceReload);
    }

    [Fact]
    public async Task A_host_that_holds_a_remote_object_of_the_instance_runs_the_reload_here_and_never_forwards_again()
    {
        host.Manager.GetPlugin(instanceId).Returns(remote);

        await ReloadAtSenderAsync();

        await host.Manager.Received(1).ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>());
        relayTargets.Should().Equal(PoolForwardTargets.InstanceReload);
    }

    [Fact]
    public async Task A_permission_the_host_refuses_comes_back_as_the_unauthorized_exception_of_a_local_reload()
    {
        host.Authorization.EnsurePermissionAsync(actor, Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new PermissionDeniedException("integrations.manage"));

        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<UnauthorizedAccessException>();

        Actions(host.Audit).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_the_host_does_not_find_comes_back_as_not_found()
    {
        host.RemoveRow();

        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceNotFoundException>();
    }

    [Fact]
    public async Task A_row_the_host_finds_being_deleted_comes_back_as_deleting()
    {
        host.RestoreRow(deleting: true);

        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceDeletingException>();
    }

    [Fact]
    public async Task A_host_that_loses_the_instance_during_the_reload_comes_back_as_the_not_reloadable_refusal_with_its_text_and_its_audit()
    {
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.FromException(new PluginInstanceNotRunningException(instanceId)));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceNotReloadableException>();

        thrown.Which.Message.Should().Contain("is not running on this replica");
        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.failed");
    }

    [Fact]
    public async Task A_host_that_lost_the_pool_during_the_reload_answers_gone_because_nothing_was_reloaded()
    {
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.FromException(new PluginInstanceNotRunningException(instanceId)));
        host.Refusals.RefusingEveryInstance("The plugin instance runs in the pool 'garage', hosted by replica 'reeve-1'. This replica cannot reach it (not_pool_host).");

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        thrown.Which.ErrorCode.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task A_reload_the_host_refuses_before_it_stops_anything_comes_back_as_the_invalid_operation_with_the_reason_of_a_local_reload()
    {
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("The release needs a newer host.")));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowExactlyAsync<InvalidOperationException>();

        thrown.Which.Message.Should().Be("The release needs a newer host.");
        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.failed");
        Actions(sender.Audit).Should().BeEmpty();
    }

    [Fact]
    public async Task A_database_fault_during_the_reload_at_the_host_is_not_a_refusal_and_stays_forward_failed()
    {
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the database failed", new Npgsql.NpgsqlException("connection lost"))));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PooledPluginCallException>();

        thrown.Which.Code.Should().Be(PoolForwardCodes.Failed);
    }

    [Theory]
    [InlineData(InstanceReloadCodes.NotFound, typeof(PluginInstanceNotFoundException))]
    [InlineData(InstanceReloadCodes.Deleting, typeof(PluginInstanceDeletingException))]
    [InlineData(InstanceReloadCodes.Forbidden, typeof(UnauthorizedAccessException))]
    [InlineData(InstanceReloadCodes.NotRunning, typeof(PluginInstanceNotReloadableException))]
    [InlineData(InstanceReloadCodes.Refused, typeof(InvalidOperationException))]
    public async Task Each_code_the_host_answers_is_thrown_at_the_sender_as_the_exception_a_local_reload_throws(string code, Type expected)
    {
        RelayOutcome(new Reeve.Application.Abstractions.OwnerAnswer.Ran(PoolForwardWire.WriteAnswer(new PoolForwardAnswer(PoolForwardWire.Failed, null, code, "the text", null))));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<Exception>();

        thrown.Which.GetType().Should().Be(expected);
    }

    [Fact]
    public async Task Any_other_failure_of_the_reload_at_the_host_stays_forward_failed_because_the_reload_may_have_run()
    {
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.FromException(new FormatException("secret detail of the host")));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PooledPluginCallException>();

        thrown.Which.Code.Should().Be(PoolForwardCodes.Failed);
        thrown.Which.Message.Should().NotContain("secret detail");
        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.failed");
        Actions(sender.Audit).Should().BeEmpty();
    }

    [Theory]
    [InlineData(PoolForwardCodes.NotHost)]
    [InlineData(PoolForwardCodes.HostFenced)]
    [InlineData(PoolForwardCodes.NotAdmitted)]
    [InlineData(PoolForwardCodes.BuildMismatch)]
    [InlineData(PoolForwardCodes.TooLarge)]
    public async Task An_answer_of_the_host_that_ran_nothing_is_a_forward_refusal_with_that_code_and_nothing_is_audited(string status)
    {
        RelayOutcome(new Reeve.Application.Abstractions.OwnerAnswer.Ran(PoolForwardWire.Of(status)));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        thrown.Which.ErrorCode.Should().Be(status);
        Actions(sender.Audit).Should().BeEmpty();
        Actions(host.Audit).Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_that_does_not_admit_the_instance_is_a_not_admitted_refusal_and_nothing_ran()
    {
        host.Manager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        thrown.Which.ErrorCode.Should().Be(PoolForwardCodes.NotAdmitted);
        await host.Manager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceAsync(default, default);
    }

    [Theory]
    [InlineData("NoOwner", PoolForwardCodes.NoHost)]
    [InlineData("NotTaken", PoolForwardCodes.NotTaken)]
    public async Task A_router_outcome_that_ran_nothing_is_a_forward_refusal_with_its_code(string outcome, string code)
    {
        RelayOutcome(outcome == "NoOwner" ? new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NoOwner) : new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NotTaken));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PluginInstanceForwardRefusedException>();

        thrown.Which.ErrorCode.Should().Be(code);
    }

    [Fact]
    public async Task A_forward_nobody_answered_is_the_unconfirmed_timeout_and_not_a_refusal()
    {
        RelayOutcome(new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.NoAnswer));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<TimeoutException>();

        thrown.Which.Message.Should().Contain("forward unconfirmed");
    }

    [Fact]
    public async Task A_relay_that_failed_is_forward_failed_and_not_a_refusal()
    {
        RelayOutcome(new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.Fault));

        var thrown = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<PooledPluginCallException>();

        thrown.Which.Code.Should().Be(PoolForwardCodes.Failed);
    }

    [Fact]
    public async Task A_reload_whose_sender_stopped_waiting_still_finishes_at_the_host_and_leaves_the_instance_running()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reloaded = false;
        var running = true;
        host.Manager.IsInstanceRunning(instanceId).Returns(_ => running);
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            running = false;
            started.SetResult();
            await release.Task.WaitAsync(call.Arg<CancellationToken>());
            running = true;
            reloaded = true;
        });
        using var askEnded = new CancellationTokenSource();
        Task<string>? hostHandling = null;
        TimeSpan? waited = null;
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                waited = call.ArgAt<Reeve.Application.Abstractions.OwnerBudget>(3).Answer;
                hostHandling = rig.Forward.Host.HandleAsync(call.ArgAt<string>(2), askEnded.Token);
                return Task.FromResult<Reeve.Application.Abstractions.OwnerAnswer>(new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.NoAnswer));
            });

        await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowAsync<TimeoutException>();
        waited.Should().Be(PoolForwardBudget.Reload + rig.Forward.SenderRouter.SendOverhead);
        await started.Task.WaitAsync(Guard);
        await askEnded.CancelAsync();
        rig.Forward.Time.Advance(PoolForwardBudget.Reload + TimeSpan.FromSeconds(1));
        reloaded.Should().BeFalse();
        release.SetResult();
        var answer = PoolForwardRig.Answer(await hostHandling!.WaitAsync(Guard));

        answer.Status.Should().Be(PoolForwardWire.Ok);
        reloaded.Should().BeTrue();
        host.Manager.IsInstanceRunning(instanceId).Should().BeTrue();
        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.completed");
    }

    [Fact]
    public async Task A_second_forwarded_reload_of_an_instance_that_is_already_reloading_at_the_host_is_refused_and_a_later_one_runs()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.SetResult();
                await release.Task;
            }
        });

        var first = ReloadAtSenderAsync();
        await started.Task.WaitAsync(Guard);
        var refused = await FluentActions.Awaiting(() => ReloadAtSenderAsync()).Should().ThrowExactlyAsync<InvalidOperationException>();
        release.SetResult();
        await first;
        await ReloadAtSenderAsync();

        refused.Which.Message.Should().Contain("already being reloaded");
        calls.Should().Be(2);
        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.completed", "plugin.reload.requested", "plugin.reload.completed");
    }

    [Fact]
    public async Task The_reload_answer_carries_the_time_the_host_finished_it_after_the_time_it_began()
    {
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            host.Clock.UtcNow.Returns(DateTimeOffset.UnixEpoch.AddSeconds(7));
            return Task.CompletedTask;
        });

        var response = await ReloadAtSenderAsync();

        (response.ReloadedAtUtc, response.ReloadCompletedAtUtc).Should().Be((DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(7)));
    }

    [Fact]
    public async Task A_second_forwarded_reload_while_the_first_holds_the_instance_stopped_is_refused_not_answered_gone()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                host.Manager.IsInstanceRunning(instanceId).Returns(false);
                host.Manager.GetPluginIncarnation(instanceId).Returns((PluginIncarnation?)null);
                rig.Forward.Plugins.GetPluginIncarnation(instanceId).Returns((PluginIncarnation?)null);
                stopped.SetResult();
                await release.Task;
            }
        });

        var first = ReloadAtSenderAsync();
        await stopped.Task.WaitAsync(Guard);
        var refused = await FluentActions.Awaiting(() => ReloadAtSenderAsync().WaitAsync(Guard)).Should().ThrowExactlyAsync<InvalidOperationException>();
        host.Manager.IsInstanceRunning(instanceId).Returns(true);
        release.SetResult();
        await first.WaitAsync(Guard);

        refused.Which.Message.Should().Contain("already being reloaded");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task A_forwarded_reload_is_not_pinned_to_the_incarnation_the_sender_saw()
    {
        host.Manager.GetPluginIncarnation(instanceId).Returns(new PluginIncarnation(rig.Forward.Plugin, PoolForwardRig.Incarnation + 1));
        rig.Forward.Plugins.GetPluginIncarnation(instanceId).Returns(new PluginIncarnation(rig.Forward.Plugin, PoolForwardRig.Incarnation + 1));

        await ReloadAtSenderAsync();

        await host.Manager.Received(1).ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_stop_of_the_host_cancels_a_reload_that_is_under_way_and_the_failure_is_audited_at_the_host()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Manager.ReloadPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
        });

        var reloading = ReloadAtSenderAsync();
        await started.Task.WaitAsync(Guard);
        await host.Stopping.CancelAsync();

        var thrown = await FluentActions.Awaiting(() => reloading).Should().ThrowAsync<PooledPluginCallException>();
        thrown.Which.Code.Should().Be(PoolForwardCodes.Failed);
        Actions(host.Audit).Should().Equal("plugin.reload.requested", "plugin.reload.failed");
    }

    private Task<PluginReloadPreviewResponse> PreviewAtSenderAsync() =>
        sender.Service.GetReloadPreviewAsync(actor, instanceId, CancellationToken.None).WaitAsync(Guard);

    private void HostHoldsBuild(string loaded, string? pending)
    {
        host.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, "/plugins/a.dll", "plugin.test"));
        host.Manager.GetLoadedAssemblySha("/plugins/a.dll").Returns(loaded);
        host.Changes.GetPendingSha("/plugins/a.dll").Returns(pending);
    }

    [Fact]
    public async Task The_preview_of_an_instance_a_pool_elsewhere_runs_shows_the_build_the_host_holds_and_only_reads_at_the_host()
    {
        HostHoldsBuild("aaa", "bbb");

        var preview = await PreviewAtSenderAsync();

        (preview.BuildKnown, preview.LoadedSha, preview.PendingSha).Should().Be((true, "aaa", "bbb"));
        relayTargets.Should().Equal(PoolForwardTargets.ReloadPreviewRead);
        Actions(host.Audit).Should().BeEmpty();
        await host.Manager.DidNotReceiveWithAnyArgs().ReloadPluginInstanceAsync(default, default);
    }

    [Fact]
    public async Task The_preview_lists_the_devices_of_the_instance_from_the_database_of_the_sender()
    {
        HostHoldsBuild("aaa", null);

        var preview = await PreviewAtSenderAsync();

        preview.AffectedDevices.Should().BeEmpty();
        preview.PendingSha.Should().BeNull();
    }

    [Fact]
    public async Task The_preview_of_a_local_instance_reads_its_own_runtime_and_forwards_nothing()
    {
        sender.Manager.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());
        sender.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Healthy, null, null, 0, null, "/plugins/b.dll", "plugin.test"));
        sender.Manager.GetLoadedAssemblySha("/plugins/b.dll").Returns("local");

        var preview = await PreviewAtSenderAsync();

        (preview.BuildKnown, preview.LoadedSha).Should().Be((true, "local"));
        relayTargets.Should().BeEmpty();
    }

    [Theory]
    [InlineData("NoOwner")]
    [InlineData("NotTaken")]
    [InlineData("NoAnswer")]
    [InlineData("Failed")]
    [InlineData(PoolForwardCodes.Gone)]
    [InlineData(PoolForwardCodes.NotHost)]
    [InlineData(PoolForwardCodes.HostFenced)]
    [InlineData(PoolForwardCodes.NotAdmitted)]
    [InlineData(PoolForwardCodes.BuildMismatch)]
    [InlineData(PoolForwardCodes.TooLarge)]
    public async Task Any_outcome_but_an_answer_shows_the_build_as_unknown_and_not_as_absent(string outcome)
    {
        HostHoldsBuild("aaa", "bbb");
        RelayOutcome(outcome switch
        {
            "NoOwner" => new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NoOwner),
            "NotTaken" => new Reeve.Application.Abstractions.OwnerAnswer.NotRun(Reeve.Application.Abstractions.OwnerNotRunReason.NotTaken),
            "NoAnswer" => new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.NoAnswer),
            "Failed" => new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.Fault),
            _ => new Reeve.Application.Abstractions.OwnerAnswer.Ran(PoolForwardWire.Of(outcome)),
        });

        var preview = await PreviewAtSenderAsync();

        (preview.BuildKnown, preview.LoadedSha, preview.PendingSha).Should().Be((false, null, null));
    }

    [Fact]
    public async Task The_preview_of_an_instance_a_pool_elsewhere_hosts_with_no_remote_object_shows_the_build_as_unknown()
    {
        sender.Manager.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        sender.Manager.IsInstanceRunning(instanceId).Returns(false);
        sender.Refusals.RefusingEveryInstance("The plugin instance runs in the pool 'garage', whose host is not known now.");
        sender.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, "plugin.test"));

        var preview = await PreviewAtSenderAsync();

        (preview.BuildKnown, preview.LoadedSha, preview.PendingSha).Should().Be((false, null, null));
        relayTargets.Should().BeEmpty();
    }

    [Fact]
    public async Task The_preview_of_an_instance_that_is_not_running_and_is_not_hosted_elsewhere_reads_its_own_runtime()
    {
        sender.Manager.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        sender.Manager.IsInstanceRunning(instanceId).Returns(false);
        sender.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, null, null, 0, null, null, "plugin.test"));

        var preview = await PreviewAtSenderAsync();

        (preview.BuildKnown, preview.LoadedSha).Should().Be((true, null));
    }

    [Fact]
    public async Task The_cancellation_of_the_caller_is_not_an_unknown_build()
    {
        using var stop = new CancellationTokenSource();
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                stop.Cancel();
                return Task.FromCanceled<Reeve.Application.Abstractions.OwnerAnswer>(call.ArgAt<CancellationToken>(4));
            });

        await FluentActions.Awaiting(() => sender.Service.GetReloadPreviewAsync(actor, instanceId, stop.Token).WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
    }

    private async Task<PluginInstanceResponse> InstanceAtSenderAsync()
    {
        sender.Manager.GetHealthSnapshot(instanceId).Returns(
            new PluginRuntimeHealthSnapshot(PluginHealthStatus.Unknown, "Instance is not running.", null, 0, null, null, null));
        return await sender.Service.GetInstanceAsync(actor, instanceId, CancellationToken.None).WaitAsync(Guard);
    }

    [Fact]
    public async Task The_instance_page_of_an_instance_a_pool_elsewhere_runs_shows_the_build_the_host_reported_and_an_update_when_they_differ()
    {
        remote.ReadBuild(rig.Entry with { LoadedSha = "aaa", PendingSha = "bbb" });

        var response = await InstanceAtSenderAsync();

        (response.LoadedAssemblySha256, response.PendingAssemblySha256, response.UpdateAvailable).Should().Be(("aaa", "bbb", true));
    }

    [Fact]
    public async Task The_instance_page_shows_no_update_when_the_host_reported_the_same_build_or_none()
    {
        remote.ReadBuild(rig.Entry with { LoadedSha = "aaa", PendingSha = "aaa" });
        var same = await InstanceAtSenderAsync();

        remote.ReadBuild(rig.Entry);
        var none = await InstanceAtSenderAsync();

        (same.UpdateAvailable, none.LoadedAssemblySha256, none.PendingAssemblySha256, none.UpdateAvailable).Should().Be((false, null, null, false));
    }

    private sealed class Side : IDisposable
    {
        private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        private readonly Guid instanceId;

        public Side(string replicaId, Guid instanceId)
        {
            this.instanceId = instanceId;
            RestoreRow(deleting: false);
            var clock = Clock;
            clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
            var identity = Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>();
            identity.ReplicaId.Returns(replicaId);
            Service = new PluginManagementService(
                db,
                Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
                Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
                new PluginRegistry(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([])),
                new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
                Manager,
                Changes,
                Audit,
                Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
                    db,
                    DataProtectionProvider.Create(nameof(PluginManagementServiceReloadForwardTests)),
                    NullLogger<IntegrationSettingsStore>.Instance),
                Authorization,
                clock,
                new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
                Substitute.For<Reeve.Infrastructure.Workloads.Consent.IDeploymentConsentStore>(),
                Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
                new WorkloadsDbContext(
                    new DbContextOptionsBuilder<WorkloadsDbContext>().UseNpgsql(ModelOnly).Options, new WorkloadsStoreOptions()),
                replicaIdentity: identity,
                activeUpdates: Substitute.For<IActivePluginUpdates>(),
                consentEnforcer: null,
                historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()),
                workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("plugin-management-tests")),
                deviceAlerts: Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(),
                changeLog: Substitute.For<Reeve.Cluster.IChangeLog>(),
                activationGate: new PluginTypeActivationGate(),
                artifactStore: Substitute.For<IPluginArtifactStore>(),
                distributedLockProvider: Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
                pluginHealthView: TestPluginHealth.Local(Manager),
                capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
                providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
                runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
                flows: Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>(),
                poolHostRefusals: Refusals);
        }

        public ISystemClock Clock { get; } = Substitute.For<ISystemClock>();

        public FixedPoolHostRefusals Refusals { get; } = FixedPoolHostRefusals.Never();

        public IPluginAssemblyChangeStore Changes { get; } = Substitute.For<IPluginAssemblyChangeStore>();

        public CancellationTokenSource Stopping { get; } = new();

        public IPluginInstanceManager Manager { get; } = Substitute.For<IPluginInstanceManager>();

        public IAuditWriter Audit { get; } = Substitute.For<IAuditWriter>();

        public IAuthorizationService Authorization { get; } = Substitute.For<IAuthorizationService>();

        public PluginManagementService Service { get; }

        public void RemoveRow()
        {
            db.PluginInstances.RemoveRange(db.PluginInstances);
            db.SaveChanges();
        }

        public void RestoreRow(bool deleting)
        {
            RemoveRow();
            var instance = new PluginInstance(instanceId, "plugin.test", "Reload Test", true, DateTimeOffset.UnixEpoch);
            db.PluginInstances.Add(instance);
            db.SaveChanges();
            if (deleting)
            {
                db.Entry(instance).Property(nameof(PluginInstance.DeletingSinceUtc)).CurrentValue = DateTimeOffset.UnixEpoch;
                db.SaveChanges();
            }
        }

        public void Dispose()
        {
            Stopping.Dispose();
            db.Dispose();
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
