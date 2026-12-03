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
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Flows;

public sealed class PluginFlowsRoutingTests
{
    private const string TypeId = "routed-type";
    private const string InstalledPath = "/plugins/routed-type/routed.dll";

    private static readonly IReadOnlyDictionary<string, object?> NoAnswers = new Dictionary<string, object?>();

    private readonly IPooledScopes scopes = Substitute.For<IPooledScopes>();
    private readonly IPooledPluginTypes types = Substitute.For<IPooledPluginTypes>();
    private readonly IPluginAssemblyPaths paths = Substitute.For<IPluginAssemblyPaths>();
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();

    public PluginFlowsRoutingTests()
    {
        scopes.OpenAsync(Arg.Any<PooledScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PooledScope>>(_ => throw new ReachedThePool());
    }

    private PluginFlows Build() => new(
        new InProcessPluginFlows(
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new DiscoveryMatcherIndex([]),
                timeProvider: TimeProvider.System,
                bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            instances),
        new PooledPluginFlows(scopes, instances, paths, TimeProvider.System, NullLogger<PooledPluginFlows>.Instance),
        types,
        paths,
        instances);

    [Fact]
    public async Task A_listed_type_with_a_native_assembly_goes_to_the_pool_with_its_resolved_path()
    {
        types.RunsInPool(TypeId).Returns(true);
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Resolved(InstalledPath, null, false));
        var subject = Guid.NewGuid();

        var start = () => Build().ConfigStartAsync(TypeId, Substitute.For<IPluginFactory>(), subject, CancellationToken.None);

        await start.Should().ThrowAsync<ReachedThePool>();
        await scopes.Received(1).OpenAsync(
            Arg.Is<PooledScopeRequest>(request => request.PluginTypeId == TypeId && request.AssemblyPath == InstalledPath && request.SubjectId == subject),
            Arg.Any<CancellationToken>());
        paths.Received(1).Resolve(TypeId);
    }

    [Fact]
    public async Task A_listed_type_without_a_native_assembly_runs_in_process()
    {
        types.RunsInPool(TypeId).Returns(true);
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Missing(false));
        var factory = Substitute.For<IPluginFactory, IConfigFlowFactory>();
        ((IConfigFlowFactory)factory).StartStep.Returns(ConfigFlowStep.InfoMessage("in-process", "In process"));

        var answer = await Build().ConfigStartAsync(TypeId, factory, Guid.NewGuid(), CancellationToken.None);

        answer.Value!.Id.Should().Be("in-process");
        await scopes.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task An_unlisted_type_runs_in_process_and_is_never_resolved()
    {
        types.RunsInPool(TypeId).Returns(false);
        var factory = Substitute.For<IPluginFactory, IConfigFlowFactory>();
        ((IConfigFlowFactory)factory).StartStep.Returns(ConfigFlowStep.InfoMessage("in-process", "In process"));
        var flows = Build();

        var answer = await flows.ConfigStartAsync(TypeId, factory, Guid.NewGuid(), CancellationToken.None);
        await flows.ConfigEndedAsync(TypeId, factory, "flow", ConfigFlowEndReason.Aborted, CancellationToken.None);

        answer.Value!.Id.Should().Be("in-process");
        paths.DidNotReceiveWithAnyArgs().Resolve(default!);
        await scopes.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task An_instance_served_by_a_pooled_plugin_goes_to_the_pool()
    {
        var instanceId = Guid.NewGuid();
        var plugin = PooledPluginOf(instanceId);
        instances.GetPlugin(instanceId).Returns(plugin);
        instances.GetLoadedPlugin(instanceId).Returns(plugin);
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Missing(false));

        var submit = () => Build().ActionSubmitAsync(TypeId, "step", NoAnswers, ActionContext(instanceId), TimeSpan.FromSeconds(30), CancellationToken.None);

        (await submit.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(TypeId);
        Build().Actions(instanceId).Should().BeEmpty();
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
        instances.GetLoadedPlugin(instanceId).Returns(plugin);
        var flows = Build();

        var answer = await flows.ActionStartAsync(instanceId, "action", CancellationToken.None);

        answer.Value!.Id.Should().Be("action-step");
        flows.Actions(instanceId).Should().ContainSingle().Which.ActionId.Should().Be("action");
        await scopes.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
        paths.DidNotReceiveWithAnyArgs().Resolve(default!);
    }

    [Fact]
    public async Task A_repair_of_a_pooled_type_goes_to_the_pool_though_its_instance_is_not_running()
    {
        types.RunsInPool(TypeId).Returns(true);
        paths.Resolve(TypeId).Returns(new PluginAssemblyPathSelection.Resolved(InstalledPath, null, false));
        var instanceId = Guid.NewGuid();

        var start = () => Build().RepairStartAsync(instanceId, TypeId, "repair", CancellationToken.None);
        var submit = () => Build().RepairSubmitAsync(TypeId, "step", NoAnswers, RepairContext(instanceId), TimeSpan.FromSeconds(30), CancellationToken.None);

        await start.Should().ThrowAsync<ReachedThePool>();
        await submit.Should().ThrowAsync<ReachedThePool>();
        await scopes.Received(2).OpenAsync(
            Arg.Is<PooledScopeRequest>(request => request.AssemblyPath == InstalledPath && request.SubjectId == instanceId),
            Arg.Any<CancellationToken>());
    }

    private static PooledPlugin PooledPluginOf(Guid instanceId)
    {
        var replicas = Substitute.For<IPoolReplicas>();
        return new PooledPlugin(
            instanceId,
            TypeId,
            InstalledPath,
            "sha",
            new Dictionary<string, string>(),
            PoolHostFakes.Create().Host,
            replicas,
            new PoolCalls(() => replicas),
            new PooledBindings(),
            TimeProvider.System,
            PooledEgressParts.WithoutGates,
            NullLoggerFactory.Instance);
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
}
