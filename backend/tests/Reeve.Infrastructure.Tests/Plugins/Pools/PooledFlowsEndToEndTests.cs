using Reeve.PluginPackaging.Loading;
using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public abstract class PooledFlowsEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string ActionId = "pair";
    private const string RepairFlowId = "fixture-repair";
    protected static readonly TimeSpan Guard = PoolHostContainer.Guard;
    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(1);
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> NoPrior =
        new Dictionary<string, IReadOnlyDictionary<string, object?>>();

    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly ObservedTimeProvider flowTime = new();
    private readonly SubjectUnbound unbound = new();
    private readonly List<ProbeFile> probes = [];
    private readonly IPluginFactory factory = Substitute.For<IPluginFactory>();
    private protected PoolHostContainer container = null!;
    private protected PluginInstanceManager manager = null!;

    private protected IPluginFlows Flows => container.Services.GetRequiredService<IPluginFlows>();

    public async ValueTask InitializeAsync()
    {
        var instances = Substitute.For<IPluginInstanceManager>();
        instances.GetPlugin(Arg.Any<Guid>()).Returns(call => manager?.GetPlugin(call.Arg<Guid>()));
        instances.GetLoadedPlugin(Arg.Any<Guid>()).Returns(call => manager?.GetPlugin(call.Arg<Guid>()));
        container = PoolHostContainer.Build(new PoolHostContainerOptions()
        {
            PluginsDirectory = _root,
            Replace = services =>
            {
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton(provider =>
                {
                    var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
                    var path = PoolFixtureAssemblies.PathOf("PluginForPool");
                    registry.TryRegister(
                        provider.GetRequiredService<PooledPluginFactories>().Create(
                            FixtureTypeId, null, path,
                            PluginDeclarations.Of(new PluginTypeDescriber().Describe(path, FixtureTypeId))),
                        PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();
                    return registry;
                });
                services.RemoveAll<IPluginInstanceManager>();
                services.AddSingleton(instances);
                services.AddSingleton<IPooledBindingCleanup>(unbound);
                services.RemoveAll<PooledPluginFlows>();
                services.AddSingleton(provider => new PooledPluginFlows(
                    provider.GetRequiredService<IPooledScopes>(),
                    provider.GetRequiredService<IPluginInstanceManager>(),
                    provider.GetRequiredService<PluginRegistry>(),
                    flowTime,
                    provider.GetRequiredService<ILogger<PooledPluginFlows>>()));
            },
        });
        manager = NewManager(pooledTypes: container.Types);
        HostServicesAre(host.Host);
        host.Host.TryGet<IDeviceReadAccess>().Returns((IDeviceReadAccess?)null);
        InstallPoolFixture();
        await container.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await manager.StopAllAsync(CancellationToken.None).WaitAsync(Guard);
        }
        finally
        {
            try
            {
                await container.DisposeAsync();
            }
            finally
            {
                foreach (var probe in probes)
                {
                    probe.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task A_step_calls_a_granted_facade_and_is_refused_an_ungranted_one_as_an_instance_is()
    {
        var scope = ScopeHost();
        var instanceProbe = await StartInstanceAsync(("facade", "devices.has-read"));
        var instanceOutcome = FacadeOutcome.Of(instanceProbe).Should().ContainSingle().Which;

        var answer = await ConfigSubmitAsync("facade", scope.Host, ("facade", "settings.declared,devices.has-read"));

        var lines = RetryOf(answer).Split('|');
        lines.Should().HaveCount(2);
        lines[0].Should().Be("facade-result:\"saved\"");
        lines[1].Should().Be($"facade-result:{instanceOutcome.Json}");
        instanceOutcome.Failed.Should().BeFalse();
        instanceOutcome.Json.Should().Be("false");
        SavedKeys(scope.Store).Should().Equal("declared");
    }

    [Fact]
    public async Task A_step_that_kept_a_facade_of_an_earlier_step_fails_without_touching_the_new_step_s_scope()
    {
        var first = ScopeHost();
        var second = ScopeHost();
        RetryOf(await ConfigSubmitAsync("keep-settings", first.Host)).Should().Be("kept");

        var answer = await ConfigSubmitAsync("write-and-use-kept", second.Host);

        RetryOf(answer).Should().Be(nameof(ObjectDisposedException));
        SavedKeys(second.Store).Should().Equal("second-step");
        SavedKeys(first.Store).Should().BeEmpty();
    }

    [Fact]
    public async Task Two_steps_of_one_type_share_statics_and_a_running_instance_does_not()
    {
        var scope = ScopeHost();
        RetryOf(await ConfigSubmitAsync("bump", scope.Host)).Should().Be("1");
        RetryOf(await ConfigSubmitAsync("bump", scope.Host)).Should().Be("2");

        var probe = await StartInstanceAsync(("facade", "flow.counter"));

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Json.Should().Be("0");
        RetryOf(await ConfigSubmitAsync("bump", scope.Host)).Should().Be("3");
    }

    [Fact]
    public async Task A_config_flow_runs_from_start_to_finish_in_the_pool()
    {
        var scope = ScopeHost();

        var start = await Flows.ConfigStartAsync(FixtureTypeId, factory, Guid.NewGuid(), CancellationToken.None).WaitAsync(Guard);
        var next = await ConfigSubmitAsync("next", scope.Host, ("host", "example"));
        var typed = await ConfigSubmitAsync(
            "types",
            scope.Host,
            PriorOf(("start", ("host", "example"))),
            ("name", "lamp"),
            ("port", JsonElement.Parse("8080")),
            ("options", JsonElement.Parse("{\"a\":1}")));
        var finish = await ConfigSubmitAsync("finish", scope.Host);

        start.Lookup.Should().Be(FlowLookup.Found);
        start.Value!.Id.Should().Be("start");
        next.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be("second");
        RetryOf(typed).Should().Be("name:String;options:JsonElement;port:JsonElement");
        var config = finish.Should().BeOfType<ConfigFlowResult.Finish>().Which.FinalConfig;
        config.Keys.Should().BeEquivalentTo("host", "port", "enabled", "nothing");
        config["host"].Should().Be("example");
        Convert.ToInt32(config["port"], System.Globalization.CultureInfo.InvariantCulture).Should().Be(8080);
        config["enabled"].Should().Be(true);
        config["nothing"].Should().BeNull();
    }

    [Fact]
    public async Task A_repair_flow_runs_for_an_instance_that_is_not_running()
    {
        var scope = ScopeHost();
        var instanceId = Guid.NewGuid();
        var issueId = Guid.NewGuid();

        var start = await Flows.RepairStartAsync(instanceId, FixtureTypeId, RepairFlowId, CancellationToken.None).WaitAsync(Guard);
        var context = await RepairSubmitAsync("context", scope.Host, instanceId, issueId);
        var finish = await RepairSubmitAsync("finish", scope.Host, instanceId, issueId);
        var unknown = await Flows.RepairStartAsync(instanceId, FixtureTypeId, "no-such-repair", CancellationToken.None).WaitAsync(Guard);

        start.Lookup.Should().Be(FlowLookup.Found);
        start.Value!.Id.Should().Be("repair-start");
        RetryOf(context).Should().Be($"repair-flow|{Guid.Empty}|{instanceId}|{issueId}|{RepairFlowId}");
        finish.Should().BeOfType<ConfigFlowResult.Finish>();
        unknown.Lookup.Should().Be(FlowLookup.UnknownFlow);
    }

    [Fact]
    public async Task A_repair_flow_of_a_running_instance_runs_on_the_factory_that_created_it_and_shares_no_memory_with_the_type_s()
    {
        var scope = ScopeHost();
        await StartInstanceAsync();
        await Flows.ActionEndedAsync(_instanceId, ActionId, "instance-flow", ConfigFlowEndReason.Aborted, CancellationToken.None).WaitAsync(Guard);
        await Flows.ConfigEndedAsync(FixtureTypeId, factory, "type-flow", ConfigFlowEndReason.Aborted, CancellationToken.None).WaitAsync(Guard);

        var repair = await RepairSubmitAsync("ended-log", scope.Host, _instanceId, Guid.NewGuid());
        var action = await ActionSubmitAsync("ended-log", scope.Host);

        RetryOf(repair).Should().BeEmpty();
        RetryOf(action).Should().Be("instance-flow:Aborted");
    }

    [Fact]
    public async Task An_action_submit_keeps_the_memory_of_an_open_config_flow_of_the_type()
    {
        var scope = ScopeHost();
        await StartInstanceAsync();
        RetryOf(await ConfigSubmitAsync("remember", scope.Host, ("value", "kept"))).Should().Be("remembered");
        RetryOf(await ConfigSubmitAsync("bump", scope.Host)).Should().Be("1");

        RetryOf(await ActionSubmitAsync("context", scope.Host)).Should().EndWith($"|{_instanceId}|{ActionId}");
        var log = await ConfigSubmitAsync("ended-log", scope.Host);
        var counter = await ConfigSubmitAsync("bump", scope.Host);

        RetryOf(log).Should().Be("remembered:kept");
        RetryOf(counter).Should().Be("2");
    }

    [Fact]
    public async Task An_action_flow_starts_through_the_instance_and_an_unknown_action_is_the_seam_s_answer()
    {
        await StartInstanceAsync();

        var start = await Flows.ActionStartAsync(_instanceId, ActionId, CancellationToken.None).WaitAsync(Guard);
        var unknown = await Flows.ActionStartAsync(_instanceId, "no-such-action", CancellationToken.None).WaitAsync(Guard);

        start.Lookup.Should().Be(FlowLookup.Found);
        start.Value!.Id.Should().Be("start");
        unknown.Lookup.Should().Be(FlowLookup.UnknownFlow);
    }

    [Fact]
    public async Task An_action_flow_writes_an_audit_entry_attributed_to_its_instance()
    {
        await StartInstanceAsync();
        var action = ScopeHost();

        var answer = await ActionSubmitAsync("audit", action.Host);

        RetryOf(answer).Should().Be("audited");
        await host.Audit.Received(1).WriteAsync("fixture.audit", "fixture", null, null, null, Arg.Any<CancellationToken>());
        host.Audit.ReceivedCalls().Should().HaveCount(1);
        action.Fakes.Audit.ReceivedCalls().Should().BeEmpty("the audit sink of an action step is the running instance's, which outlives the step");
    }

    [Fact]
    public async Task A_background_run_of_an_action_step_writes_audit_after_the_step_s_scope_closed()
    {
        await StartInstanceAsync();
        var action = ScopeHost();
        var probe = NewProbe();

        var answer = await ActionSubmitAsync("audit-later", action.Host, ("probe", probe.Path), ("gate", GateOf(probe)));
        await unbound.WhenUnboundAsync(_instanceId);
        await File.WriteAllTextAsync(GateOf(probe), "open", TestContext.Current.CancellationToken);

        RetryOf(answer).Should().Be("detached");
        await ExpectLineAsync(probe, "late-audit:worked");
        await host.Audit.Received(1).WriteAsync("fixture.late-audit", "fixture", null, null, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_action_step_cannot_take_a_connection_lease_or_subscribe_a_state_feed()
    {
        await StartInstanceAsync();
        var action = ScopeHost();
        action.Fakes.Host.TryGet<IDeviceReadAccess>().Returns(Substitute.For<IDeviceReadAccess>());
        action.Fakes.Host.Has<IDeviceReadAccess>().Returns(true);
        action.Fakes.Host.Has<IPluginConnectionOwnership>().Returns(true);
        action.Fakes.Host.TryGet<IPluginConnectionOwnership>().Returns(Substitute.For<IPluginConnectionOwnership>());

        var answer = await ActionSubmitAsync("lease-and-feed", action.Host);

        RetryOf(answer).Should().StartWith($"ownership:none;feed:{nameof(NotSupportedException)}:");
    }

    [Fact]
    public async Task A_step_that_outlives_its_bound_loses_its_host_services_after_the_close_wait()
    {
        var scope = ScopeHost();
        var probe = NewProbe();
        var subjectId = Guid.NewGuid();
        var deadline = PooledDeadlines.Over(Bound);
        var parked = ConfigSubmitAsync("park-then-write", scope.Host, subjectId, ("probe", probe.Path), ("gate", GateOf(probe)));
        await probe.WaitForLineAsync("parked");
        await flowTime.WaitForTimerAsync(deadline);

        flowTime.Advance(deadline);
        var timedOut = async () => await parked;

        await timedOut.Should().ThrowAsync<TimeoutException>();
        await unbound.WhenUnboundAsync(subjectId);
        await File.WriteAllTextAsync(GateOf(probe), "open", TestContext.Current.CancellationToken);
        await ExpectLineAsync(probe, $"late-write:{nameof(ObjectDisposedException)}");
        SavedKeys(scope.Store).Should().BeEmpty();
    }

    [Fact]
    public async Task An_end_hook_reaches_the_type_s_factory()
    {
        var scope = ScopeHost();

        await Flows.ConfigEndedAsync(FixtureTypeId, factory, "flow-9", ConfigFlowEndReason.Aborted, CancellationToken.None).WaitAsync(Guard);
        var log = await ConfigSubmitAsync("ended-log", scope.Host);

        RetryOf(log).Should().Be("flow-9:Aborted");
    }

    private protected static string RetryOf(ConfigFlowResult result) =>
        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message;

    private protected static string GateOf(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "gate");

    private protected static IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> PriorOf(params (string Step, (string Key, object? Value) Answer)[] steps) =>
        steps.ToDictionary(step => step.Step, step => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { [step.Answer.Key] = step.Answer.Value });

    private static IReadOnlyList<string> SavedKeys(IIntegrationSettingsStore store) =>
        store.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IIntegrationSettingsStore.SaveValueAsync))
            .Select(call => (string)call.GetArguments()[1]!)
            .ToList();

    private static async Task ExpectLineAsync(ProbeFile probe, string line)
    {
        try
        {
            await probe.WaitForLineAsync(line);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The probe never showed '{line}'. It shows: {string.Join(" | ", probe.Lines())}");
        }
    }

    private protected static ScopeHostFacts ScopeHost()
    {
        var fakes = PoolHostFakes.Create();
        var store = Substitute.For<IIntegrationSettingsStore>();
        var access = Substitute.For<ISettingsStoreAccess>();
        access.WithSettingsStoreAsync(Arg.Any<Func<IIntegrationSettingsStore, CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<IIntegrationSettingsStore, CancellationToken, Task>>()(store, call.Arg<CancellationToken>()));
        fakes.Host.TryGet<ISettingsStoreAccess>().Returns(access);
        fakes.Host.Has<ISettingsStoreAccess>().Returns(true);
        fakes.Host.TryGet<IDeviceReadAccess>().Returns((IDeviceReadAccess?)null);
        fakes.Host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        return new ScopeHostFacts(fakes, store);
    }

    private protected ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private protected async Task<ProbeFile> StartInstanceAsync(params (string Key, string Value)[] config)
    {
        var replica = await container.ReplicaAsync();
        var probe = NewProbe();
        SetConfig([("probe", probe.Path), .. config]);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(Guard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        return probe;
    }

    private protected Task<ConfigFlowResult> ConfigSubmitAsync(string stepId, IPluginHostServices services, params (string Key, object? Value)[] answers) =>
        ConfigSubmitAsync(stepId, services, NoPrior, answers);

    private protected Task<ConfigFlowResult> ConfigSubmitAsync(
        string stepId,
        IPluginHostServices services,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> prior,
        params (string Key, object? Value)[] answers) =>
        ConfigSubmitAsync(stepId, services, prior, Guid.NewGuid(), answers);

    private protected Task<ConfigFlowResult> ConfigSubmitAsync(string stepId, IPluginHostServices services, Guid subjectId, params (string Key, object? Value)[] answers) =>
        ConfigSubmitAsync(stepId, services, NoPrior, subjectId, answers);

    private async Task<ConfigFlowResult> ConfigSubmitAsync(
        string stepId,
        IPluginHostServices services,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> prior,
        Guid subjectId,
        (string Key, object? Value)[] answers)
    {
        var context = new ConfigFlowContext
        {
            FlowId = "config-flow",
            UserId = Guid.Empty,
            PluginTypeId = FixtureTypeId,
            PriorStepAnswers = prior,
            HostServices = services,
        };
        var answer = await Flows.ConfigSubmitAsync(factory, stepId, AnswersOf(answers), context, subjectId, Bound, CancellationToken.None).WaitAsync(Guard);
        answer.Lookup.Should().Be(FlowLookup.Found);
        return answer.Value!;
    }

    private async Task<ConfigFlowResult> RepairSubmitAsync(string stepId, IPluginHostServices services, Guid instanceId, Guid issueId)
    {
        var context = new RepairFlowContext
        {
            FlowId = "repair-flow",
            UserId = Guid.Empty,
            PluginInstanceId = instanceId,
            RepairFlowId = RepairFlowId,
            IssueId = issueId,
            PriorStepAnswers = NoPrior,
            HostServices = services,
        };
        var answer = await Flows.RepairSubmitAsync(FixtureTypeId, stepId, AnswersOf([]), context, Bound, CancellationToken.None).WaitAsync(Guard);
        answer.Lookup.Should().Be(FlowLookup.Found);
        return answer.Value!;
    }

    private async Task<ConfigFlowResult> ActionSubmitAsync(string stepId, IPluginHostServices services, params (string Key, object? Value)[] answers)
    {
        var context = new InstanceActionContext
        {
            FlowId = "action-flow",
            UserId = Guid.Empty,
            PluginInstanceId = _instanceId,
            ActionId = ActionId,
            PriorStepAnswers = NoPrior,
            HostServices = services,
        };
        var answer = await Flows.ActionSubmitAsync(FixtureTypeId, stepId, AnswersOf(answers), context, Bound, CancellationToken.None).WaitAsync(Guard);
        answer.Lookup.Should().Be(FlowLookup.Found);
        return answer.Value!;
    }

    private static Dictionary<string, object?> AnswersOf((string Key, object? Value)[] answers) =>
        answers.ToDictionary(answer => answer.Key, answer => answer.Value);

    private protected sealed record ScopeHostFacts(PoolHostFakes Fakes, IIntegrationSettingsStore Store)
    {
        public IPluginHostServices Host => Fakes.Host;
    }

    [Fact]
    public async Task A_flow_continues_after_the_pool_is_lost_between_two_steps()
    {
        var scope = ScopeHost();
        await ConfigSubmitAsync("next", scope.Host);
        var first = await container.ReplicaAsync();

        await LoseAndAwaitReturnAsync(first);
        var answer = await ConfigSubmitAsync(
            "prior", scope.Host, PriorOf(("start", ("host", "example"))));

        RetryOf(answer).Should().Be("start.host=example:String");
    }

    [Fact]
    public async Task A_step_in_flight_when_the_pool_is_lost_answers_retry_and_the_resubmit_works()
    {
        var scope = ScopeHost();
        var probe = NewProbe();
        var first = await container.ReplicaAsync();
        var inFlight = ConfigSubmitAsync("park", scope.Host, ("probe", probe.Path), ("gate", GateOf(probe)));
        await probe.WaitForLineAsync("parked");

        await LoseAndAwaitReturnAsync(first);
        var answer = await inFlight;
        var resubmitted = await ConfigSubmitAsync("next", scope.Host);

        RetryOf(answer).Should().Be(PooledPluginFlows.RestartedMessage);
        resubmitted.Should().BeOfType<ConfigFlowResult.NextStep>().Which.Step.Id.Should().Be("second");
    }

    private async Task LoseAndAwaitReturnAsync(PoolReplica replica)
    {
        await container.LosePoolAsync();
        var relaunched = await container.PoolReturnsAsync();
        relaunched.ReplicaId.Should().NotBe(replica.ReplicaId);
    }

    private sealed class SubjectUnbound : IPooledBindingCleanup
    {
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> signals = new();

        public void Unbound(PooledBinding binding) => SignalOf(binding.SubjectId).TrySetResult();

        public Task WhenUnboundAsync(Guid subjectId) => SignalOf(subjectId).Task.WaitAsync(Guard);

        private TaskCompletionSource SignalOf(Guid subjectId) =>
            signals.GetOrAdd(subjectId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}

public sealed class PooledFlowsEndToEndTestsOverWebSocket : PooledFlowsEndToEndTests
{
    [Fact]
    public async Task A_config_step_runs_in_the_connecting_process()
    {
        var scope = ScopeHost();

        RetryOf(await ConfigSubmitAsync("process", scope.Host)).Should().Be(container.ConnectedProcess!.ProcessId.ToString());
    }
}
