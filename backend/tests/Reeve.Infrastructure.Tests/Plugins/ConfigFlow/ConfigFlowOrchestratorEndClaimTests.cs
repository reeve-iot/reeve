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
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static PluginInstanceResponse CreatedInstance(string typeId) =>
        new(Guid.NewGuid(), typeId, "End hook", "End hook Instance", true, "Healthy", null, null, DateTimeOffset.UtcNow,
            new Dictionary<string, string>());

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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), management,
            redis: new FlowEndClaims().Multiplexer);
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

    [Fact]
    public async Task A_finish_whose_instance_create_outlasts_the_deadline_is_never_reported_as_expired()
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
        var store = new InMemoryConfigFlowStore();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management, redis: new FlowEndClaims().Multiplexer);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);

        store.Deadlines[flowId] = DateTimeOffset.UtcNow.AddDays(-1);
        var swept = await orchestrator.EndExpiredAsync(flowId, DateTimeOffset.UtcNow, CancellationToken.None);
        release.SetResult();

        swept.Should().BeNull("the Finish decided this flow's end before the sweep looked");
        (await submit.WaitAsync(Patience)).Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await Settled(orchestrator);
        factory.Ends.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Two_sweeps_of_the_same_flow_tell_the_plugin_once_whichever_claims_first(bool secondReplicaFirst)
    {
        var plugin = new EndHookActionPlugin();
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        manager.GetPlugin(instanceId).Returns(plugin);
        manager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var claims = new FlowEndClaims();
        var firstStore = new InMemoryConfigFlowStore();
        var secondStore = new InMemoryConfigFlowStore();
        var first = BuildOrchestrator(firstStore, BuildRegistry(factory), pluginInstanceManager: manager, redis: claims.Multiplexer);
        var second = BuildOrchestrator(secondStore, BuildRegistry(factory), pluginInstanceManager: manager, redis: claims.Multiplexer);
        var (flowId, _) = await first.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        await secondStore.CreateAsync(firstStore.Peek(flowId), CancellationToken.None);
        firstStore.Deadlines[flowId] = secondStore.Deadlines[flowId] = DateTimeOffset.UtcNow.AddDays(-1);
        var now = DateTimeOffset.UtcNow;

        var (earlier, later) = secondReplicaFirst ? (second, first) : (first, second);
        var won = await earlier.EndExpiredAsync(flowId, now, CancellationToken.None);
        var lost = await later.EndExpiredAsync(flowId, now, CancellationToken.None);

        won.Should().NotBeNull();
        lost.Should().BeNull();
        firstStore.HasFlow(flowId).Should().BeFalse();
        secondStore.HasFlow(flowId).Should().BeFalse("the sweeper that lost removes the state its claim holder did not");
        await Settled(first);
        await Settled(second);
        plugin.Ends.Should().Equal(new EndCall(flowId, ConfigFlowEndReason.Expired));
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), management,
            redis: new FlowEndClaims().Multiplexer);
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), redis: new FlowEndClaims().Multiplexer);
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), submitTimeoutMs: 100,
            redis: new FlowEndClaims().Multiplexer);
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), pluginInstanceManager: instanceManager,
            redis: new FlowEndClaims().Multiplexer, lifetime: lifetime);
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory),
            auditWriter: auditWriter, redis: new FlowEndClaims().Multiplexer);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);

        await auditWriter.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.configflow.aborted"
                && e.Metadata!.GetType().GetProperty("actionId") == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_end_claim_and_the_call_claim_live_as_long_as_the_options_say_and_each_is_taken_once_per_flow()
    {
        var plugin = new EndHookActionPlugin();
        var claims = new FlowEndClaims();
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), pluginInstanceManager: instanceManager,
            redis: claims.Multiplexer);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        await Settled(orchestrator);

        claims.Sets.Should().Contain(set => set.Key == ConfigFlowOrchestrator.TombstoneKey(flowId))
            .And.Contain(set => set.Key == ConfigFlowEndHookRunner.HookInvokedKey(flowId));
        claims.Sets.Should().NotBeEmpty().And.OnlyContain(set => set.Ttl == new ConfigFlowOptions().EndClaimTtl());
    }

    [Theory]
    [InlineData(1800, 3600)]
    [InlineData(86400, 60)]
    [InlineData(60, 86400)]
    public void An_end_claim_outlives_the_flows_own_state(int ttlSeconds, int backstopSeconds)
    {
        var options = new ConfigFlowOptions { TtlSeconds = ttlSeconds, ExpiryBackstopSeconds = backstopSeconds };

        options.EndClaimTtl().Should().BeGreaterThan(options.StateLifetime(TimeSpan.FromSeconds(ttlSeconds)),
            "a claim taken while the state exists must not lapse before the state does, or a sweep would read it as no end");
    }

    [Fact]
    public async Task A_flow_whose_end_was_claimed_but_whose_delete_failed_takes_no_further_step_or_abort()
    {
        var submits = 0;
        var plugin = new EndHookActionPlugin
        {
            Submit = (_, _) =>
            {
                Interlocked.Increment(ref submits);
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Poll("a-step1", 1000));
            },
        };
        var harness = await StartHookedActionFlowAsync(plugin);
        harness.Store.FailNextDelete = true;
        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);
        harness.Store.HasFlow(harness.FlowId).Should().BeTrue("the delete failed, so the state is still there");

        var submit = () => SubmitFirstStepAsync(harness);
        var abortAgain = () => harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);

        await submit.Should().ThrowAsync<ConfigFlowNotFoundException>();
        await abortAgain.Should().ThrowAsync<ConfigFlowNotFoundException>();
        submits.Should().Be(0, "a flow whose end the plugin was told of runs no more steps");
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().ContainSingle();
    }

    [Fact]
    public async Task A_delivery_that_starts_while_the_host_is_stopping_leaves_the_call_claim_free()
    {
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var plugin = new EndHookActionPlugin();
        var claims = new FlowEndClaims();
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), pluginInstanceManager: instanceManager,
            redis: claims.Multiplexer, lifetime: lifetime);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        await Settled(orchestrator);

        plugin.Ends.Should().BeEmpty("a stopping host runs no hook");
        claims.Keys.Should().NotContain(ConfigFlowEndHookRunner.HookInvokedKey(flowId), "another replica may still tell the plugin");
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), auditWriter: auditWriter,
            redis: new FlowEndClaims().Multiplexer);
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
        orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), auditWriter: auditWriter,
            redis: new FlowEndClaims().Multiplexer, submitTimeoutMs: 200);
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
        var claims = new FlowEndClaims();
        var db = claims.Multiplexer.GetDatabase();
        var parked = new Dictionary<string, RedisValue>();
        db.StringGetDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(ci => parked.Remove((string)ci.Arg<RedisKey>()!, out var value) ? value : RedisValue.Null);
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
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory), redis: claims.Multiplexer, dataProtection: dataProtection);
        var (flowId, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
        var pendingKey = OAuthStepHandler.BuildPendingTokensKey(flowId, "oauth-step");
        var protector = dataProtection.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);
        parked[pendingKey] = System.Text.Json.JsonSerializer.Serialize(
            new PendingOAuthTokens(protector.Protect("access"), null, DateTimeOffset.UtcNow.AddHours(1), "read"),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var submit = orchestrator.SubmitAsync(TestUserId, flowId, "oauth-step", new Dictionary<string, object?>(), CancellationToken.None);
        await entered.Task.WaitAsync(Patience);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);
        release.SetResult();

        var late = async () => await submit.WaitAsync(Patience);
        await late.Should().ThrowAsync<ConfigFlowNotFoundException>();
        db.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IDatabase.StringSetAsync))
            .Should().NotContain(call => ((RedisKey)call.GetArguments()[0]!).ToString() == pendingKey,
                "a flow that is over has no next submit to hand its tokens to");
    }
}
