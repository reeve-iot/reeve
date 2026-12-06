using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private sealed class FlowEndClaims
    {
        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        public List<(string Key, TimeSpan? Ttl)> Sets { get; } = [];

        public IConnectionMultiplexer Multiplexer { get; }

        public FlowEndClaims()
        {
            var db = Substitute.For<IDatabase>();
            db.StringSetAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue>(), Arg.Any<TimeSpan?>(), Arg.Any<bool>(),
                    Arg.Any<When>(), Arg.Any<CommandFlags>())
                .Returns(call =>
                {
                    var key = call.Arg<RedisKey>().ToString();
                    lock (Keys)
                    {
                        Sets.Add((key, call.Arg<TimeSpan?>()));
                        return Task.FromResult(call.Arg<When>() != When.NotExists || Keys.Add(key));
                    }
                });
            db.KeyExistsAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(call =>
                {
                    lock (Keys)
                    {
                        return Task.FromResult(Keys.Contains(call.Arg<RedisKey>().ToString()));
                    }
                });
            Multiplexer = Substitute.For<IConnectionMultiplexer>();
            Multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(db);
        }
    }

    private sealed record EndCall(string FlowId, ConfigFlowEndReason Reason);

    private sealed class EndHookActionPlugin : IReevePlugin, IInstanceActionFlowProvider
    {
        public Func<string, CancellationToken, Task<ConfigFlowResult>> Submit { get; init; } =
            (_, _) => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Poll("a-step1", 1000));

        public Func<CancellationToken, ValueTask>? OnEnded { get; set; }

        public List<EndCall> Ends { get; } = [];

        public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows => [new Flow(this)];

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Flow(EndHookActionPlugin owner) : IInstanceActionFlow
        {
            public string ActionId => "commission";
            public string Label => "Commission a device";
            public ConfigFlowStep StartStep => ConfigFlowStep.Form("a-step1", "Enter code", []);

            public Task<ConfigFlowResult> SubmitAsync(
                string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken)
                => owner.Submit(stepId, cancellationToken);

            public async ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
            {
                lock (owner.Ends) owner.Ends.Add(new EndCall(flowId, reason));
                if (owner.OnEnded is { } onEnded) await onEnded(cancellationToken);
            }
        }
    }

    private sealed class EndHookConfigFactory : IPluginFactory, IConfigFlowFactory
    {
        public string PluginTypeId => "test-end-hook";
        public string DisplayName => "End hook";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public List<EndCall> Ends { get; } = [];

        public Func<CancellationToken, Task<ConfigFlowResult>>? Submit { get; init; }

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
            => Submit is { } submit
                ? submit(ct)
                : Task.FromResult<ConfigFlowResult>(stepId == "step1"
                    ? new ConfigFlowResult.Finish(new Dictionary<string, object?>())
                    : new ConfigFlowResult.Poll("step1", 1000));

        public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
        {
            lock (Ends) Ends.Add(new EndCall(flowId, reason));
            return ValueTask.CompletedTask;
        }
    }

    private sealed record ActionHarness(
        ConfigFlowOrchestrator Orchestrator, InMemoryConfigFlowStore Store, FlowEndClaims Claims, string FlowId, Guid InstanceId);

    private static async Task<ActionHarness> StartHookedActionFlowAsync(
        EndHookActionPlugin plugin, int submitTimeoutMs = 30_000, int endHookTimeoutMs = 5_000, TimeProvider? time = null,
        IAuditWriter? auditWriter = null)
    {
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var claims = new FlowEndClaims();
        var store = new InMemoryConfigFlowStore();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager,
            redis: claims.Multiplexer, submitTimeoutMs: submitTimeoutMs, endHookTimeoutMs: endHookTimeoutMs, time: time, auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        return new ActionHarness(orchestrator, store, claims, flowId, instanceId);
    }

    private static Task<ConfigFlowSubmitResult> SubmitFirstStepAsync(ActionHarness harness) =>
        harness.Orchestrator.SubmitAsync(TestUserId, harness.FlowId, "a-step1", new Dictionary<string, object?>(), CancellationToken.None);

    [Fact]
    public async Task Aborting_an_action_flow_tells_the_plugin_once_with_the_aborted_reason()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);

        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);
        var second = () => harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);
        await second.Should().ThrowAsync<ConfigFlowNotFoundException>();

        await Settled(harness.Orchestrator);
        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.Aborted));
    }

    [Fact]
    public async Task An_abort_that_another_end_already_claimed_answers_as_the_flow_already_ended()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);
        harness.Claims.Keys.Add(ConfigFlowOrchestrator.TombstoneKey(harness.FlowId));

        var abort = () => harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);

        await abort.Should().ThrowAsync<ConfigFlowNotFoundException>();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flow_the_plugin_finishes_is_never_reported_as_ended()
    {
        var plugin = new EndHookActionPlugin
        {
            Submit = (_, _) => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>())),
        };
        var harness = await StartHookedActionFlowAsync(plugin);

        var result = await SubmitFirstStepAsync(harness);

        result.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flow_the_plugin_ends_with_an_error_result_is_never_reported_as_ended()
    {
        var plugin = new EndHookActionPlugin
        {
            Submit = (_, _) => Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("no")),
        };
        var harness = await StartHookedActionFlowAsync(plugin);

        var result = await SubmitFirstStepAsync(harness);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        harness.Store.HasFlow(harness.FlowId).Should().BeFalse();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flow_the_plugin_keeps_open_with_retry_or_poll_is_not_reported_as_ended()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);

        var result = await SubmitFirstStepAsync(harness);

        result.Should().BeOfType<ConfigFlowSubmitResult.Poll>();
        harness.Store.HasFlow(harness.FlowId).Should().BeTrue();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_step_that_times_out_tells_the_plugin_with_the_timed_out_reason()
    {
        var plugin = new EndHookActionPlugin
        {
            Submit = async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new ConfigFlowResult.Error("unreachable");
            },
        };
        var harness = await StartHookedActionFlowAsync(plugin, submitTimeoutMs: 100);

        var result = await SubmitFirstStepAsync(harness);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.TimedOut));
    }

    [Fact]
    public async Task A_step_that_throws_tells_the_plugin_with_the_failed_reason()
    {
        var plugin = new EndHookActionPlugin { Submit = (_, _) => throw new InvalidOperationException("boom") };
        var harness = await StartHookedActionFlowAsync(plugin);

        var result = await SubmitFirstStepAsync(harness);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.Failed));
    }

    private static readonly DateTimeOffset LongAfterTheDeadline = DateTimeOffset.UtcNow.AddDays(1);

    [Fact]
    public async Task A_flow_past_its_deadline_tells_the_plugin_once_with_the_expired_reason()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);

        var first = await harness.Orchestrator.EndExpiredAsync(harness.FlowId, LongAfterTheDeadline, CancellationToken.None);
        var second = await harness.Orchestrator.EndExpiredAsync(harness.FlowId, LongAfterTheDeadline, CancellationToken.None);
        await Settled(harness.Orchestrator);

        first.Should().NotBeNull();
        second.Should().BeNull("the state is gone after the first end");
        harness.Store.HasFlow(harness.FlowId).Should().BeFalse();
        harness.Store.Deadlines.Should().NotContainKey(harness.FlowId);
        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.Expired));
    }

    [Fact]
    public async Task A_flow_not_yet_due_is_left_alone()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);

        var ended = await harness.Orchestrator.EndExpiredAsync(harness.FlowId, DateTimeOffset.UtcNow, CancellationToken.None);
        await Settled(harness.Orchestrator);

        ended.Should().BeNull();
        harness.Store.HasFlow(harness.FlowId).Should().BeTrue();
        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_flow_the_host_already_ended_is_not_reported_again_when_the_sweep_finds_it()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);
        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);
        harness.Store.Deadlines[harness.FlowId] = DateTimeOffset.UtcNow.AddHours(-1);

        var ended = await harness.Orchestrator.EndExpiredAsync(harness.FlowId, LongAfterTheDeadline, CancellationToken.None);
        await Settled(harness.Orchestrator);

        ended.Should().BeNull();
        harness.Store.Deadlines.Should().NotContainKey(harness.FlowId, "the entry of a flow whose state is gone is removed");
        plugin.Ends.Should().ContainSingle().Which.Reason.Should().Be(ConfigFlowEndReason.Aborted);
    }

    [Fact]
    public async Task A_state_an_end_failed_to_delete_is_removed_by_the_sweep_without_a_second_call()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);
        harness.Store.FailNextDelete = true;
        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);
        harness.Store.HasFlow(harness.FlowId).Should().BeTrue("the delete failed");

        var ended = await harness.Orchestrator.EndExpiredAsync(harness.FlowId, LongAfterTheDeadline, CancellationToken.None);
        await Settled(harness.Orchestrator);

        ended.Should().BeNull("the abort's claim decided this flow's end");
        harness.Store.HasFlow(harness.FlowId).Should().BeFalse();
        plugin.Ends.Should().ContainSingle().Which.Reason.Should().Be(ConfigFlowEndReason.Aborted);
    }

    [Fact]
    public async Task An_expired_flow_whose_instance_is_no_longer_running_is_claimed_without_a_plugin_call()
    {
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);
        harness.Store.Replace(harness.Store.Peek(harness.FlowId) with { ActionFlowInstanceId = Guid.NewGuid() });

        var ended = await harness.Orchestrator.EndExpiredAsync(harness.FlowId, LongAfterTheDeadline, CancellationToken.None);
        await Settled(harness.Orchestrator);

        ended.Should().NotBeNull();
        plugin.Ends.Should().BeEmpty();
    }

    [Fact]
    public async Task A_hook_that_throws_does_not_fail_the_abort()
    {
        var plugin = new EndHookActionPlugin { OnEnded = _ => throw new InvalidOperationException("secret-detail") };
        var harness = await StartHookedActionFlowAsync(plugin);

        var abort = () => harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None);

        await abort.Should().NotThrowAsync();
        harness.Store.HasFlow(harness.FlowId).Should().BeFalse();
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().ContainSingle();
    }

    [Fact]
    public async Task A_hook_that_never_returns_does_not_delay_the_abort_and_is_given_up_at_the_hook_bound()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new EndHookActionPlugin
        {
            OnEnded = async _ =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken);
            },
        };
        var time = new FakeTimeProvider();
        var harness = await StartHookedActionFlowAsync(plugin, endHookTimeoutMs: 200, time: time);

        await harness.Orchestrator.AbortAsync(TestUserId, harness.FlowId, CancellationToken.None).WaitAsync(Patience);

        harness.Store.HasFlow(harness.FlowId).Should().BeFalse();
        await entered.Task.WaitAsync(Patience);
        time.Advance(TimeSpan.FromMilliseconds(200));
        await Settled(harness.Orchestrator);
        plugin.Ends.Should().ContainSingle();
    }

    [Fact]
    public async Task A_plugin_that_does_not_override_the_hook_aborts_as_before()
    {
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(new ActionFlowPlugin());
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var store = new InMemoryConfigFlowStore();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager,
            redis: new FlowEndClaims().Multiplexer);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Aborting_a_config_flow_tells_the_factory_and_finishing_one_does_not()
    {
        var factory = new EndHookConfigFactory();
        var orchestrator = BuildOrchestrator(new InMemoryConfigFlowStore(), BuildRegistry(factory),
            redis: new FlowEndClaims().Multiplexer);
        var (aborted, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var (finished, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, aborted, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, finished, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        await Settled(orchestrator);
        factory.Ends.Should().Equal(new EndCall(aborted, ConfigFlowEndReason.Aborted));
    }
}
