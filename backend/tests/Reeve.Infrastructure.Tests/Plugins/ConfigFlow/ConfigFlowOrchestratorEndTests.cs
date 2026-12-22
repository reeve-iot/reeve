using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static PluginInstanceResponse CreatedInstance(string typeId) =>
        new(Guid.NewGuid(), typeId, "End hook", "End hook Instance", true, "Healthy", null, null, DateTimeOffset.UtcNow,
            new Dictionary<string, string>());

    [Fact]
    public async Task A_flow_started_on_one_replica_is_finished_on_another()
    {
        var factory = new TwoStepPluginFactory();
        var store = new ConfigFlowDialogs();
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlyCollection<string>?>()).Returns(CreatedInstance(factory.PluginTypeId));
        var first = BuildOrchestrator(store, BuildRegistry(factory), management);
        var second = BuildOrchestrator(store, BuildRegistry(factory), management);
        var (flowId, _) = await first.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var next = await second.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?> { ["name"] = "n" }, CancellationToken.None);
        var done = await first.SubmitAsync(TestUserId, flowId, "step2", new Dictionary<string, object?>(), CancellationToken.None);

        next.Should().BeOfType<ConfigFlowSubmitResult.NextStep>().Which.Step.Id.Should().Be("step2");
        done.Should().BeOfType<ConfigFlowSubmitResult.Done>();
    }

    [Fact]
    public async Task A_step_finished_twice_on_two_replicas_creates_one_instance_and_refuses_the_second_as_busy_and_then_as_gone()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new EndHookConfigFactory
        {
            Submit = async _ =>
            {
                entered.SetResult();
                await release.Task;
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>());
            },
        };
        var store = new ConfigFlowDialogs();
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlyCollection<string>?>()).Returns(CreatedInstance(factory.PluginTypeId));
        var first = BuildOrchestrator(store, BuildRegistry(factory), management);
        var second = BuildOrchestrator(store, BuildRegistry(factory), management);
        var (flowId, _) = await first.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var running = first.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);
        var again = () => second.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        await again.Should().ThrowAsync<ConfigFlowBusyException>();
        release.SetResult();
        (await running.WaitAsync(Patience)).Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await again.Should().ThrowAsync<ConfigFlowNotFoundException>();

        await management.ReceivedWithAnyArgs(1).CreateInstanceAsync(default, default!, default, default);
    }

    [Fact]
    public async Task An_abort_during_the_instance_create_of_a_finished_config_flow_does_not_tell_the_plugin_it_was_aborted()
    {
        var factory = new EndHookConfigFactory();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(async _ =>
            {
                entered.SetResult();
                await release.Task;
                return CreatedInstance(factory.PluginTypeId);
            });
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), management);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);

        var abort = () => orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        await abort.Should().ThrowAsync<ConfigFlowNotFoundException>("the plugin's Finish was decided first");
        release.SetResult();

        (await submit.WaitAsync(Patience)).Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await Settled(orchestrator);
        factory.Ends.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_finish_or_error_the_plugin_returns_after_an_abort_won_is_not_carried_out(bool finish)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new EndHookActionPlugin
        {
            Submit = async (_, _) =>
            {
                entered.SetResult();
                await release.Task;
                return finish ? new ConfigFlowResult.Finish(new Dictionary<string, object?>()) : new ConfigFlowResult.Error("no");
            },
        };
        var harness = await StartHookedActionFlowAsync(plugin);
        var submit = SubmitFirstStepAsync(harness);
        await entered.Task.WaitAsync(Patience);

        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);
        release.SetResult();

        var late = async () => await submit.WaitAsync(Patience);
        await late.Should().ThrowAsync<ConfigFlowNotFoundException>("the flow was aborted before the plugin's result was decided");
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.Aborted));
    }

    [Fact]
    public async Task A_config_flow_finish_that_loses_to_an_abort_creates_no_instance()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new EndHookConfigFactory
        {
            Submit = async _ =>
            {
                entered.SetResult();
                await release.Task;
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>());
            },
        };
        var management = Substitute.For<IPluginManagementService>();
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), management);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        release.SetResult();

        var late = async () => await submit.WaitAsync(Patience);
        await late.Should().ThrowAsync<ConfigFlowNotFoundException>();
        await management.DidNotReceiveWithAnyArgs().CreateInstanceAsync(default, default!, default, default);
        await Settled(orchestrator);
        factory.Ends.Should().Equal(new EndCall(flowId, ConfigFlowEndReason.Aborted));
    }

    [Fact]
    public async Task A_config_flow_step_that_throws_tells_the_factory_with_the_failed_reason()
    {
        var factory = new EndHookConfigFactory { Submit = _ => throw new InvalidOperationException("boom") };
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory));
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        await Settled(orchestrator);
        factory.Ends.Should().Equal(new EndCall(flowId, ConfigFlowEndReason.Failed));
    }

    [Fact]
    public async Task A_config_flow_step_that_times_out_tells_the_factory_with_the_timed_out_reason()
    {
        var factory = new EndHookConfigFactory
        {
            Submit = async ct =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ConfigFlowResult.Error("unreachable");
            },
        };
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), submitTimeoutMs: 100);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        await Settled(orchestrator);
        factory.Ends.Should().Equal(new EndCall(flowId, ConfigFlowEndReason.TimedOut));
    }

    [Fact]
    public async Task A_sensitive_answer_the_host_cannot_decrypt_tells_the_plugin_with_the_failed_reason()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);

        var result = await harness.Orchestrator.SubmitAsync(TestUserId, harness.FlowId, "a-step1",
            new Dictionary<string, object?> { ["code"] = ConfigFlowOrchestrator.EncryptedPrefix + "not-a-protected-value" }, CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.Failed));
    }

    [Fact]
    public async Task The_hooks_token_is_cancelled_when_its_bound_passes()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new EndHookActionPlugin
        {
            OnEnded = async ct =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { cancelled.TrySetResult(true); throw; }
            },
        };
        var time = new FakeTimeProvider();
        var harness = await StartHookedActionFlowAsync(plugin, endHookTimeoutMs: 200, time: time);

        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None).WaitAsync(Patience);
        await entered.Task.WaitAsync(Patience);
        cancelled.Task.IsCompleted.Should().BeFalse("the bound has not passed");
        time.Advance(TimeSpan.FromMilliseconds(200));

        (await cancelled.Task.WaitAsync(Patience)).Should().BeTrue();
    }

    [Fact]
    public async Task The_hooks_token_is_cancelled_when_the_host_is_stopping()
    {
        using var stopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenCancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new EndHookActionPlugin
        {
            OnEnded = async ct =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { seenCancelled.TrySetResult(true); throw; }
            },
        };
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), pluginInstanceManager: instanceManager, lifetime: lifetime);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        await entered.Task.WaitAsync(Patience);
        stopping.Cancel();

        (await seenCancelled.Task.WaitAsync(Patience)).Should().BeTrue();
    }

    [Fact]
    public async Task Aborting_an_action_flow_is_audited_in_the_action_flow_family()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var harness = await StartHookedActionFlowAsync(new EndHookActionPlugin(), auditWriter: auditWriter);

        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);

        await ReceivedActionFlowEndAsync(auditWriter, "pluginactionflow.aborted", harness.InstanceId);
    }

    [Fact]
    public async Task An_action_flow_whose_plugin_throws_is_audited_in_the_action_flow_family()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var plugin = new EndHookActionPlugin { Submit = (_, _) => throw new InvalidOperationException("boom") };
        var harness = await StartHookedActionFlowAsync(plugin, auditWriter: auditWriter);

        await SubmitFirstStepAsync(harness);

        await ReceivedActionFlowEndAsync(auditWriter, "pluginactionflow.crashed", harness.InstanceId);
    }

    [Fact]
    public async Task An_action_flow_whose_plugin_returns_an_error_is_audited_in_the_action_flow_family()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var plugin = new EndHookActionPlugin { Submit = (_, _) => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("no")) };
        var harness = await StartHookedActionFlowAsync(plugin, auditWriter: auditWriter);

        await SubmitFirstStepAsync(harness);

        await ReceivedActionFlowEndAsync(auditWriter, "pluginactionflow.crashed", harness.InstanceId);
    }

    [Fact]
    public async Task An_action_flow_step_that_times_out_is_audited_in_the_action_flow_family()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var plugin = new EndHookActionPlugin { Submit = async (_, _) => { await Task.Delay(Timeout.Infinite, TestContext.Current.CancellationToken); return null!; } };
        var harness = await StartHookedActionFlowAsync(plugin, submitTimeoutMs: 100, auditWriter: auditWriter);

        await SubmitFirstStepAsync(harness);

        await ReceivedActionFlowEndAsync(auditWriter, "pluginactionflow.timeout", harness.InstanceId);
    }

    private static async Task ReceivedActionFlowEndAsync(IAuditWriter auditWriter, string action, Guid instanceId)
    {
        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == action && e.EntityType == "PluginInstance" && e.EntityId == instanceId),
            Arg.Any<CancellationToken>());
        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action.StartsWith("plugin.configflow.")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Aborting_a_config_flow_is_audited_in_the_config_flow_family()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var factory = new EndHookConfigFactory();
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory),
            auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.aborted"
                && e.Metadata!.GetType().GetProperty("actionId") == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_abort_while_the_host_is_stopping_runs_no_hook()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var plugin = new EndHookActionPlugin();
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), pluginInstanceManager: instanceManager, lifetime: lifetime);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        await Settled(orchestrator);

        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_that_throws_after_an_abort_took_the_flow_is_not_audited_as_a_crash()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new EndHookConfigFactory
        {
            Submit = async _ =>
            {
                entered.SetResult();
                await proceed.Task;
                throw new InvalidOperationException("boom");
            },
        };
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        proceed.SetResult();
        await submit.WaitAsync(Patience);
        await Settled(orchestrator);

        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.crashed"), Arg.Any<CancellationToken>());
        factory.Ends.Should().Equal(new EndCall(flowId, ConfigFlowEndReason.Aborted));
    }

    [Fact]
    public async Task A_step_that_times_out_after_an_abort_took_the_flow_is_not_audited_as_a_timeout()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        ConfigFlowOrchestrator? orchestrator = null;
        var flowId = string.Empty;
        var factory = new EndHookConfigFactory
        {
            Submit = async _ =>
            {
                await orchestrator!.AbortAsync(TestUserId, flowId, CancellationToken.None);
                await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
                return new ConfigFlowResult.Error("unreachable");
            },
        };
        orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), auditWriter: auditWriter, submitTimeoutMs: 200);
        (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None).WaitAsync(Patience);
        await Settled(orchestrator);

        await auditWriter.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.timeout"), Arg.Any<CancellationToken>());
        factory.Ends.Should().Equal(new EndCall(flowId, ConfigFlowEndReason.Aborted));
    }

    [Fact]
    public async Task An_oauth_step_whose_finish_lost_to_an_abort_does_not_park_its_tokens_again()
    {
        var popup = PopupCallback();
        var dataProtection = new ServiceCollection().AddDataProtection().Services.BuildServiceProvider()
            .GetRequiredService<IDataProtectionProvider>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new HangingOAuth2PluginFactory
        {
            Hang = false,
            FinishAfter = async () =>
            {
                entered.SetResult();
                await release.Task;
            },
        };
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory), dataProtection: dataProtection, oneTimeTokens: popup.Tokens);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        var protector = dataProtection.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);
        await popup.Handler.SavePendingTokensAsync(flowId, "oauth-step",
            new PendingOAuthTokens(protector.Protect("access"), null, DateTimeOffset.UtcNow.AddHours(1), "read"), CancellationToken.None);
        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "oauth-step", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        release.SetResult();

        var late = async () => await submit.WaitAsync(Patience);
        await late.Should().ThrowAsync<ConfigFlowNotFoundException>();
        (await popup.Handler.ConsumePendingTokensAsync(flowId, "oauth-step", CancellationToken.None))
            .Should().BeNull("a flow that is over has no next submit to hand its tokens to");
    }
}
