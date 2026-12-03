using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class InProcessPluginFlowsTests
{
    private const string TypeId = "flows-type";
    private static readonly IReadOnlyDictionary<string, object?> NoAnswers = new Dictionary<string, object?>();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly IPluginInstanceManager instanceManager = Substitute.For<IPluginInstanceManager>();
    private readonly Dictionary<string, IPluginFactory> registered = new(StringComparer.OrdinalIgnoreCase);

    private InProcessPluginFlows Build() => new(
        new PluginRegistry(registered, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
        instanceManager);

    private static IPluginFactory PlainFactory()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(TypeId);
        return factory;
    }

    private static (IPluginFactory Factory, IConfigFlowFactory Flows) ConfigFactory(ConfigFlowStep? startStep)
    {
        var factory = Substitute.For<IPluginFactory, IConfigFlowFactory>();
        factory.PluginTypeId.Returns(TypeId);
        var flows = (IConfigFlowFactory)factory;
        flows.StartStep.Returns(startStep);
        return (factory, flows);
    }

    private static ConfigFlowContext ConfigContext() => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginTypeId = TypeId,
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = Substitute.For<IPluginHostServices>(),
    };

    private static RepairFlowContext RepairContext(Guid instanceId, string repairFlowId) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = instanceId,
        RepairFlowId = repairFlowId,
        IssueId = Guid.NewGuid(),
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = Substitute.For<IPluginHostServices>(),
    };

    private static InstanceActionContext ActionContext(Guid instanceId, string actionId) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = instanceId,
        ActionId = actionId,
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = Substitute.For<IPluginHostServices>(),
    };

    private static IRepairFlow RepairFlow(string repairFlowId, string startStepId)
    {
        var flow = Substitute.For<IRepairFlow>();
        flow.RepairFlowId.Returns(repairFlowId);
        flow.StartStep.Returns(ConfigFlowStep.InfoMessage(startStepId, "Fix it"));
        return flow;
    }

    private static IRepairFlowFactory RepairFactory(params IRepairFlow[] flows)
    {
        var factory = Substitute.For<IRepairFlowFactory>();
        factory.RepairFlows.Returns(flows);
        return factory;
    }

    private static IInstanceActionFlow ActionFlow(string actionId, string label = "Label", string? capability = null)
    {
        var flow = Substitute.For<IInstanceActionFlow>();
        flow.ActionId.Returns(actionId);
        flow.Label.Returns(label);
        flow.RequiredClientCapability.Returns(capability);
        flow.StartStep.Returns(ConfigFlowStep.InfoMessage($"{actionId}-start", "Go"));
        return flow;
    }

    private static IReevePlugin ActionPlugin(params IInstanceActionFlow[] flows)
    {
        var plugin = Substitute.For<IReevePlugin, IInstanceActionFlowProvider>();
        ((IInstanceActionFlowProvider)plugin).InstanceActionFlows.Returns(flows);
        return plugin;
    }

    [Fact]
    public async Task A_config_start_of_a_type_with_a_start_step_finds_it()
    {
        var step = ConfigFlowStep.InfoMessage("start", "Hello");
        var (factory, _) = ConfigFactory(step);

        var answer = await Build().ConfigStartAsync(TypeId, factory, Guid.NewGuid(), CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeSameAs(step);
    }

    [Fact]
    public async Task A_config_start_of_a_type_without_a_config_flow_has_no_flows()
    {
        var answer = await Build().ConfigStartAsync(TypeId, PlainFactory(), Guid.NewGuid(), CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
        answer.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_config_start_of_a_factory_without_a_start_step_has_no_start_step()
    {
        var (factory, _) = ConfigFactory(null);

        var answer = await Build().ConfigStartAsync(TypeId, factory, Guid.NewGuid(), CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoStartStep);
        answer.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_config_submit_returns_the_result_of_the_factory()
    {
        var (factory, flows) = ConfigFactory(ConfigFlowStep.InfoMessage("start", "Hello"));
        var expected = new ConfigFlowResult.Retry("again");
        var context = ConfigContext();
        var answers = new Dictionary<string, object?> { ["k"] = "v" };
        flows.SubmitAsync("start", answers, context, Arg.Any<CancellationToken>()).Returns(Task.FromResult<ConfigFlowResult>(expected));

        var answer = await Build().ConfigSubmitAsync(factory, "start", answers, context, Guid.NewGuid(), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task A_config_submit_to_a_type_without_a_config_flow_has_no_flows()
    {
        var answer = await Build().ConfigSubmitAsync(
            PlainFactory(), "start", NoAnswers, ConfigContext(), Guid.NewGuid(), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
        answer.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_config_submit_passes_the_cancellation_token_to_the_factory()
    {
        var (factory, flows) = ConfigFactory(ConfigFlowStep.InfoMessage("start", "Hello"));
        using var source = new CancellationTokenSource();
        flows.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<ConfigFlowContext>(), source.Token)
            .Returns(Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry("seen")));

        var answer = await Build().ConfigSubmitAsync(
            factory, "start", NoAnswers, ConfigContext(), Guid.NewGuid(), Bound, source.Token);

        answer.Value.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task A_config_end_runs_the_end_hook_of_the_factory()
    {
        var (factory, flows) = ConfigFactory(ConfigFlowStep.InfoMessage("start", "Hello"));

        await Build().ConfigEndedAsync(TypeId, factory, "flow-1", ConfigFlowEndReason.Aborted, CancellationToken.None);

        await flows.Received(1).OnFlowEndedAsync("flow-1", ConfigFlowEndReason.Aborted, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_config_end_of_a_type_without_a_config_flow_does_nothing()
    {
        var act = () => Build().ConfigEndedAsync(TypeId, PlainFactory(), "flow-1", ConfigFlowEndReason.Aborted, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_repair_start_prefers_the_instance_s_factory_and_falls_back_to_the_type_s()
    {
        var instanceId = Guid.NewGuid();
        var typeFactory = Substitute.For<IPluginFactory, IRepairFlowFactory>();
        typeFactory.PluginTypeId.Returns(TypeId);
        var typeFlow = RepairFlow("fix", "from-type");
        ((IRepairFlowFactory)typeFactory).RepairFlows.Returns(new[] { typeFlow });
        registered[TypeId] = typeFactory;
        var built1 = RepairFactory(RepairFlow("fix", "from-instance"));
        instanceManager.GetRepairFlowFactory(instanceId).Returns(built1);
        var flows = Build();

        var preferred = await flows.RepairStartAsync(instanceId, TypeId, "fix", CancellationToken.None);
        var built2 = RepairFactory();
        instanceManager.GetRepairFlowFactory(instanceId).Returns(built2);
        var fallback = await flows.RepairStartAsync(instanceId, TypeId, "fix", CancellationToken.None);
        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);
        var withoutInstanceFactory = await flows.RepairStartAsync(instanceId, TypeId, "fix", CancellationToken.None);

        preferred.Value!.Id.Should().Be("from-instance");
        fallback.Value!.Id.Should().Be("from-type");
        withoutInstanceFactory.Value!.Id.Should().Be("from-type");
    }

    [Fact]
    public async Task A_repair_start_with_no_repair_flows_has_no_flows()
    {
        var instanceId = Guid.NewGuid();
        registered[TypeId] = PlainFactory();
        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);

        var answer = await Build().RepairStartAsync(instanceId, TypeId, "fix", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
        answer.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_repair_start_of_a_type_the_registry_does_not_know_has_no_flows()
    {
        var instanceId = Guid.NewGuid();
        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);

        var answer = await Build().RepairStartAsync(instanceId, TypeId, "fix", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
    }

    [Fact]
    public async Task A_repair_start_of_an_id_no_flow_has_is_unknown()
    {
        var instanceId = Guid.NewGuid();
        var built3 = RepairFactory(RepairFlow("fix", "start"));
        instanceManager.GetRepairFlowFactory(instanceId).Returns(built3);

        var answer = await Build().RepairStartAsync(instanceId, TypeId, "other", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.UnknownFlow);
        answer.Value.Should().BeNull();
    }

    [Fact]
    public async Task A_repair_submit_returns_the_result_of_the_flow()
    {
        var instanceId = Guid.NewGuid();
        var flow = RepairFlow("fix", "start");
        var expected = new ConfigFlowResult.Finish(new Dictionary<string, object?>());
        var context = RepairContext(instanceId, "fix");
        flow.SubmitAsync("start", NoAnswers, context, Arg.Any<CancellationToken>()).Returns(Task.FromResult<ConfigFlowResult>(expected));
        var built4 = RepairFactory(flow);
        instanceManager.GetRepairFlowFactory(instanceId).Returns(built4);

        var answer = await Build().RepairSubmitAsync(TypeId, "start", NoAnswers, context, Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task A_repair_submit_with_no_repair_flows_has_no_flows()
    {
        var instanceId = Guid.NewGuid();
        instanceManager.GetRepairFlowFactory(instanceId).Returns((IRepairFlowFactory?)null);

        var answer = await Build().RepairSubmitAsync(
            TypeId, "start", NoAnswers, RepairContext(instanceId, "fix"), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
    }

    [Fact]
    public async Task A_repair_submit_of_an_id_no_flow_has_is_unknown()
    {
        var instanceId = Guid.NewGuid();
        var built5 = RepairFactory(RepairFlow("fix", "start"));
        instanceManager.GetRepairFlowFactory(instanceId).Returns(built5);

        var answer = await Build().RepairSubmitAsync(
            TypeId, "start", NoAnswers, RepairContext(instanceId, "other"), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.UnknownFlow);
    }

    [Fact]
    public void Actions_of_an_instance_that_is_not_loaded_are_empty()
    {
        instanceManager.GetLoadedPlugin(Arg.Any<Guid>()).Returns((IReevePlugin?)null);

        Build().Actions(Guid.NewGuid()).Should().BeEmpty();
    }

    [Fact]
    public void Actions_of_an_instance_without_action_flows_are_empty()
    {
        var instanceId = Guid.NewGuid();
        instanceManager.GetLoadedPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

        Build().Actions(instanceId).Should().BeEmpty();
    }

    [Fact]
    public void Actions_list_each_action_flow_with_its_label_and_required_capability()
    {
        var instanceId = Guid.NewGuid();
        var built6 = ActionPlugin(
            ActionFlow("one", "First", "needs.camera"), ActionFlow("two", "Second"));
        instanceManager.GetLoadedPlugin(instanceId).Returns(built6);

        Build().Actions(instanceId).Should().Equal(
            new ActionEntry("one", "First", "needs.camera"), new ActionEntry("two", "Second", null));
    }

    [Fact]
    public void Actions_throw_when_the_action_flow_getter_of_the_plugin_throws()
    {
        var instanceId = Guid.NewGuid();
        var plugin = Substitute.For<IReevePlugin, IInstanceActionFlowProvider>();
        ((IInstanceActionFlowProvider)plugin).InstanceActionFlows.Returns(_ => throw new InvalidOperationException("getter"));
        instanceManager.GetLoadedPlugin(instanceId).Returns(plugin);

        var act = () => Build().Actions(instanceId);

        act.Should().Throw<InvalidOperationException>().WithMessage("getter");
    }

    [Fact]
    public async Task An_action_start_finds_the_start_step_of_the_flow()
    {
        var instanceId = Guid.NewGuid();
        var flow = ActionFlow("commission");
        var built7 = ActionPlugin(ActionFlow("other"), flow);
        instanceManager.GetPlugin(instanceId).Returns(built7);

        var answer = await Build().ActionStartAsync(instanceId, "commission", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeSameAs(flow.StartStep);
    }

    [Fact]
    public async Task An_action_start_of_an_instance_that_is_not_running_is_not_running()
    {
        instanceManager.GetPlugin(Arg.Any<Guid>()).Returns((IReevePlugin?)null);

        var answer = await Build().ActionStartAsync(Guid.NewGuid(), "commission", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NotRunning);
    }

    [Fact]
    public async Task An_action_start_of_an_instance_without_action_flows_has_no_flows()
    {
        var instanceId = Guid.NewGuid();
        instanceManager.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

        var answer = await Build().ActionStartAsync(instanceId, "commission", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
    }

    [Fact]
    public async Task An_action_start_of_an_id_no_flow_has_is_unknown()
    {
        var instanceId = Guid.NewGuid();
        var built8 = ActionPlugin(ActionFlow("other"));
        instanceManager.GetPlugin(instanceId).Returns(built8);

        var answer = await Build().ActionStartAsync(instanceId, "commission", CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.UnknownFlow);
    }

    [Fact]
    public async Task An_action_submit_returns_the_result_of_the_flow()
    {
        var instanceId = Guid.NewGuid();
        var flow = ActionFlow("commission");
        var expected = new ConfigFlowResult.Retry("again");
        var context = ActionContext(instanceId, "commission");
        flow.SubmitAsync("step", NoAnswers, context, Arg.Any<CancellationToken>()).Returns(Task.FromResult<ConfigFlowResult>(expected));
        var built9 = ActionPlugin(flow);
        instanceManager.GetPlugin(instanceId).Returns(built9);

        var answer = await Build().ActionSubmitAsync(TypeId, "step", NoAnswers, context, Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.Found);
        answer.Value.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task An_action_submit_to_an_instance_that_is_not_running_is_not_running()
    {
        var instanceId = Guid.NewGuid();
        instanceManager.GetPlugin(instanceId).Returns((IReevePlugin?)null);

        var answer = await Build().ActionSubmitAsync(
            TypeId, "step", NoAnswers, ActionContext(instanceId, "commission"), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NotRunning);
    }

    [Fact]
    public async Task An_action_submit_to_an_instance_without_action_flows_has_no_flows()
    {
        var instanceId = Guid.NewGuid();
        instanceManager.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());

        var answer = await Build().ActionSubmitAsync(
            TypeId, "step", NoAnswers, ActionContext(instanceId, "commission"), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.NoFlows);
    }

    [Fact]
    public async Task An_action_submit_of_an_id_no_flow_has_is_unknown()
    {
        var instanceId = Guid.NewGuid();
        var built10 = ActionPlugin(ActionFlow("other"));
        instanceManager.GetPlugin(instanceId).Returns(built10);

        var answer = await Build().ActionSubmitAsync(
            TypeId, "step", NoAnswers, ActionContext(instanceId, "commission"), Bound, CancellationToken.None);

        answer.Lookup.Should().Be(FlowLookup.UnknownFlow);
    }

    [Fact]
    public async Task An_action_end_runs_the_end_hook_of_the_flow()
    {
        var instanceId = Guid.NewGuid();
        var flow = ActionFlow("commission");
        var built11 = ActionPlugin(flow);
        instanceManager.GetPlugin(instanceId).Returns(built11);

        await Build().ActionEndedAsync(instanceId, "commission", "flow-1", ConfigFlowEndReason.Expired, CancellationToken.None);

        await flow.Received(1).OnFlowEndedAsync("flow-1", ConfigFlowEndReason.Expired, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_action_end_of_an_instance_that_is_gone_does_nothing()
    {
        instanceManager.GetPlugin(Arg.Any<Guid>()).Returns((IReevePlugin?)null);

        var act = () => Build().ActionEndedAsync(Guid.NewGuid(), "commission", "flow-1", ConfigFlowEndReason.Expired, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_plugin_exception_passes_through_unchanged()
    {
        var thrown = new InvalidOperationException("plugin broke");
        var instanceId = Guid.NewGuid();
        var (configFactory, configFlows) = ConfigFactory(ConfigFlowStep.InfoMessage("start", "Hello"));
        configFlows.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<ConfigFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ConfigFlowResult>(thrown));
        var repair = RepairFlow("fix", "start");
        repair.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<RepairFlowContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ConfigFlowResult>(thrown));
        var built12 = RepairFactory(repair);
        instanceManager.GetRepairFlowFactory(instanceId).Returns(built12);
        var action = ActionFlow("commission");
        action.SubmitAsync(Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<InstanceActionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ConfigFlowResult>(thrown));
        var built13 = ActionPlugin(action);
        instanceManager.GetPlugin(instanceId).Returns(built13);
        var flows = Build();

        var config = await Record.ExceptionAsync(() => flows.ConfigSubmitAsync(
            configFactory, "start", NoAnswers, ConfigContext(), Guid.NewGuid(), Bound, CancellationToken.None));
        var repairs = await Record.ExceptionAsync(() => flows.RepairSubmitAsync(
            TypeId, "start", NoAnswers, RepairContext(instanceId, "fix"), Bound, CancellationToken.None));
        var actions = await Record.ExceptionAsync(() => flows.ActionSubmitAsync(
            TypeId, "start", NoAnswers, ActionContext(instanceId, "commission"), Bound, CancellationToken.None));

        config.Should().BeSameAs(thrown);
        repairs.Should().BeSameAs(thrown);
        actions.Should().BeSameAs(thrown);
    }
}
