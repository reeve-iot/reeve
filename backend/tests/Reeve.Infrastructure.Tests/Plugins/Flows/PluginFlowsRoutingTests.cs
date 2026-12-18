using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Flows;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Declarations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class PluginFlowsRoutingTests
{
    private const string TypeId = "routed-type";
    private const string InstalledPath = "/plugins/routed-type/routed.dll";

    private static readonly IReadOnlyDictionary<string, object?> NoAnswers = new Dictionary<string, object?>();

    private readonly IFlowScopes scopes = Substitute.For<IFlowScopes>();
    private readonly PluginRegistry registry = PooledFactories.EmptyRegistry(TimeProvider.System);
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();

    public PluginFlowsRoutingTests()
    {
        scopes.OpenAsync(Arg.Any<PooledScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PooledScope>>(_ => throw new ReachedThePool());
    }

    private PluginFlows Build() => new(
        new InProcessPluginFlows(registry, instances),
        new PooledPluginFlows(scopes, instances, registry, TimeProvider.System, NullLogger<PooledPluginFlows>.Instance),
        registry,
        instances);

    private PooledPluginFactory RegisterPooled(string? version = "2.1.0")
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var declared = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Routed", "A routed type", PluginCategory.InputOutput, [], [], [], [], [], true),
            new PluginPartsDescriptor([], [], []));
        var factory = PooledFactories.FactoriesOver(replicas, new PoolCalls(() => replicas), new PooledBindings(), TimeProvider.System)
            .Create(TypeId, version, InstalledPath, declared);
        registry.Register(factory, version);
        return factory;
    }

    [Fact]
    public async Task A_config_flow_of_a_pooled_type_runs_in_the_pool_from_the_registered_factory()
    {
        var registered = RegisterPooled();
        var subject = Guid.NewGuid();

        var start = () => Build().ConfigStartAsync(TypeId, Substitute.For<IPluginFactory>(), subject, CancellationToken.None);

        await start.Should().ThrowAsync<ReachedThePool>();
        await scopes.Received(1).OpenAsync(
            Arg.Is<PooledScopeRequest>(request =>
                request.PluginTypeId == TypeId && request.AssemblyPath == InstalledPath && request.SubjectId == subject
                && request.Version == "2.1.0" && ReferenceEquals(request.Declared, registered.Declared)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_type_whose_factory_a_host_registered_runs_in_process()
    {
        var factory = Substitute.For<IPluginFactory, IConfigFlowFactory>();
        factory.PluginTypeId.Returns(TypeId);
        ((IConfigFlowFactory)factory).StartStep.Returns(ConfigFlowStep.InfoMessage("in-process", "In process"));
        registry.Register(factory, "1.0.0");

        var answer = await Build().ConfigStartAsync(TypeId, factory, Guid.NewGuid(), CancellationToken.None);

        answer.Value!.Id.Should().Be("in-process");
        await scopes.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task An_instance_served_by_a_pooled_plugin_goes_to_the_pool()
    {
        var replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, new ActionsCaller(), CancellationToken.None);
        var replicas = Substitute.For<IPoolReplicas>();
        replicas.TryGetLocal(PoolIds.Default).Returns(replica);
        replicas.Find(replica.ReplicaId).Returns(replica);
        var instanceId = Guid.NewGuid();
        var plugin = PooledPluginOf(instanceId, replicas);
        await plugin.StartAsync(CancellationToken.None);
        instances.GetPlugin(instanceId).Returns(plugin);
        instances.GetLoadedOrRemotePlugin(instanceId).Returns(plugin);
        var flows = Build();

        var submit = () => flows.ActionSubmitAsync(TypeId, "step", NoAnswers, ActionContext(instanceId), TimeSpan.FromSeconds(30), CancellationToken.None);
        var started = await flows.ActionStartAsync(instanceId, "action", CancellationToken.None);
        await flows.ActionEndedAsync(instanceId, "action", "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);

        (await submit.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(TypeId);
        flows.Actions(instanceId).Should().ContainSingle().Which.ActionId.Should().Be("action");
        started.Value!.Id.Should().Be("first");
        ActionsCaller.Targets.Should().Contain([FlowTargets.ActionStart, FlowTargets.ActionEnded]);
    }

    [Fact]
    public async Task An_in_process_instance_runs_in_process()
    {
        var instanceId = Guid.NewGuid();
        var plugin = Substitute.For<IReevePlugin, IInstanceActionFlowProvider>();
        var flow = Substitute.For<IInstanceActionFlow>();
        flow.ActionId.Returns("action");
        flow.Label.Returns("Action");
        flow.StartStep.Returns(ConfigFlowStep.InfoMessage("action-step", "Action"));
        ((IInstanceActionFlowProvider)plugin).InstanceActionFlows.Returns([flow]);
        instances.GetPlugin(instanceId).Returns(plugin);
        instances.GetLoadedOrRemotePlugin(instanceId).Returns(plugin);
        var flows = Build();

        var answer = await flows.ActionStartAsync(instanceId, "action", CancellationToken.None);

        answer.Value!.Id.Should().Be("action-step");
        flows.Actions(instanceId).Should().ContainSingle().Which.ActionId.Should().Be("action");
        await scopes.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task A_supervised_instance_offers_the_actions_of_its_pooled_plugin_and_starts_them_in_the_pool()
    {
        var replica = new PoolReplica(PoolIds.Default, PoolReplicaId.New(), Environment.ProcessId, new ActionsCaller(), CancellationToken.None);
        var replicas = Substitute.For<IPoolReplicas>();
        replicas.TryGetLocal(PoolIds.Default).Returns(replica);
        replicas.Find(replica.ReplicaId).Returns(replica);
        var instanceId = Guid.NewGuid();
        var plugin = PooledPluginOf(instanceId, replicas);
        await plugin.StartAsync(CancellationToken.None);
        instances.GetPlugin(instanceId).Returns(plugin);
        instances.GetLoadedOrRemotePlugin(instanceId).Returns(plugin);
        instances.IsSupervised(instanceId).Returns(true);
        var flows = Build();

        var started = await flows.ActionStartAsync(instanceId, "action", CancellationToken.None);

        flows.Actions(instanceId).Should().ContainSingle().Which.ActionId.Should().Be("action");
        started.Value!.Id.Should().Be("first");
    }

    [Fact]
    public async Task A_repair_of_a_pooled_type_goes_to_the_pool_though_its_instance_is_not_running()
    {
        RegisterPooled();
        var instanceId = Guid.NewGuid();

        var start = () => Build().RepairStartAsync(instanceId, TypeId, "repair", CancellationToken.None);
        var submit = () => Build().RepairSubmitAsync(TypeId, "step", NoAnswers, RepairContext(instanceId), TimeSpan.FromSeconds(30), CancellationToken.None);

        await start.Should().ThrowAsync<ReachedThePool>();
        await submit.Should().ThrowAsync<ReachedThePool>();
        await scopes.Received(2).OpenAsync(
            Arg.Is<PooledScopeRequest>(request => request.AssemblyPath == InstalledPath && request.SubjectId == instanceId),
            Arg.Any<CancellationToken>());
    }

    private static PooledPlugin PooledPluginOf(Guid instanceId, IPoolReplicas? served = null)
    {
        var replicas = served ?? Substitute.For<IPoolReplicas>();
        return new PooledPlugin(
            instanceId,
            TypeId,
            PoolFixtureAssemblies.PathOf("PluginForPool"),
            null,
            PooledFactories.MinimalDeclaration,
            InertTypeVerification.Instance,
            PooledFactories.Hashes,
            InertFileOffers.Instance,
            new Dictionary<string, string>(),
            PoolHostFakes.Create().Host,
            replicas,
            FixedPoolAssignments.Placing(TypeId),
            new PoolCalls(() => replicas),
            new PooledBindings(),
            TimeProvider.System,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance,
            TimeSpan.FromSeconds(3),
            PooledTestBudgets.Defaults,
            new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance),
                10_000);
    }

    private static InstanceActionContext ActionContext(Guid instanceId) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = instanceId,
        ActionId = "action",
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = Substitute.For<IPluginHostServices>(),
    };

    private static RepairFlowContext RepairContext(Guid instanceId) => new()
    {
        FlowId = "flow",
        UserId = Guid.NewGuid(),
        PluginInstanceId = instanceId,
        RepairFlowId = "repair",
        IssueId = Guid.NewGuid(),
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = Substitute.For<IPluginHostServices>(),
    };

    private sealed class ReachedThePool : Exception;

    private sealed class ActionsCaller : IPoolCaller
    {
        private static readonly ConcurrentQueue<string> Seen = new();

        public static IReadOnlyCollection<string> Targets => Seen.ToArray();

        public Task<TResponse> CallAsync<TRequest, TResponse>(
            string target,
            TRequest request,
            JsonTypeInfo<TRequest> requestInfo,
            JsonTypeInfo<TResponse> responseInfo,
            PoolCallOptions options,
            CancellationToken cancellationToken)
        {
            Seen.Enqueue(target);
            var menu = new InstanceMenu(null, null, [new ActionFlowEntry("action", "Action", null)], []);
            object reply = target switch
            {
                LifecycleTargets.Create => new CreateInstanceResponse(new InstanceCapabilities([InstanceContracts.Actions], new InstanceFacts(null, null, null, null, null, null))),
                LifecycleTargets.Start => new StartInstanceResponse(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch), menu),
                LifecycleTargets.Menu => menu,
                FlowTargets.ActionStart => new FlowStepAnswer(new FlowStep("first", "First", null, FlowStepMode.InfoMessage, null, null, null, false, null, null, null)),
                _ => new PoolEmpty(),
            };
            return Task.FromResult((TResponse)reply);
        }
    }
}
