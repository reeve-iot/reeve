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

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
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
        ConfigFlowOrchestrator Orchestrator, ConfigFlowDialogs Store, string FlowId, Guid InstanceId);

    private static async Task<ActionHarness> StartHookedActionFlowAsync(
        EndHookActionPlugin plugin, int submitTimeoutMs = 30_000, int endHookTimeoutMs = 5_000, TimeProvider? time = null,
        IAuditWriter? auditWriter = null)
    {
        var factory = new ActionFlowFactory();
        var instanceId = Guid.NewGuid();
        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetPlugin(instanceId).Returns(plugin);
        instanceManager.GetPluginTypeId(instanceId).Returns(factory.PluginTypeId);
        var store = new ConfigFlowDialogs();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager, submitTimeoutMs: submitTimeoutMs, endHookTimeoutMs: endHookTimeoutMs, time: time, auditWriter: auditWriter);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);
        return new ActionHarness(orchestrator, store, flowId, instanceId);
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

    [Fact]
    public async Task An_expired_action_flow_tells_the_plugin_and_is_audited_in_the_action_flow_family()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);
        var expired = new ExpiredConfigFlowHandler(EndHookOf(harness.Orchestrator), auditWriter);

        await expired.HandleAsync(harness.FlowId, harness.Store.Cluster.StateOf(harness.FlowId)!, CancellationToken.None);
        await Settled(harness.Orchestrator);

        plugin.Ends.Should().Equal(new EndCall(harness.FlowId, ConfigFlowEndReason.Expired));
        await ReceivedActionFlowEndAsync(auditWriter, "pluginactionflow.expired", harness.InstanceId);
    }

    [Fact]
    public async Task An_expired_action_flow_whose_instance_is_no_longer_running_is_audited_without_a_plugin_call()
    {
        var auditWriter = Substitute.For<IAuditWriter>();
        var plugin = new EndHookActionPlugin();
        var harness = await StartHookedActionFlowAsync(plugin);
        var gone = Guid.NewGuid();
        var expired = new ExpiredConfigFlowHandler(EndHookOf(harness.Orchestrator), auditWriter);

        await expired.HandleAsync(harness.FlowId,
            ConfigFlowOrchestrator.Write(harness.Store.Peek(harness.FlowId) with { ActionFlowInstanceId = gone }), CancellationToken.None);
        await Settled(harness.Orchestrator);

        plugin.Ends.Should().BeEmpty();
        await ReceivedActionFlowEndAsync(auditWriter, "pluginactionflow.expired", gone);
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
        var store = new ConfigFlowDialogs();
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), pluginInstanceManager: instanceManager);
        var (flowId, _) = await orchestrator.StartActionFlowAsync(TestUserId, instanceId, "commission", CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, flowId, CancellationToken.None);

        store.HasFlow(flowId).Should().BeFalse();
    }

    [Fact]
    public async Task Aborting_a_config_flow_tells_the_factory_and_finishing_one_does_not()
    {
        var factory = new EndHookConfigFactory();
        var orchestrator = BuildOrchestrator(new ConfigFlowDialogs(), BuildRegistry(factory));
        var (aborted, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
        var (finished, _) = await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);

        await orchestrator.AbortAsync(TestUserId, aborted, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, finished, "step1", new Dictionary<string, object?>(), CancellationToken.None);

        await Settled(orchestrator);
        factory.Ends.Should().Equal(new EndCall(aborted, ConfigFlowEndReason.Aborted));
    }
}
