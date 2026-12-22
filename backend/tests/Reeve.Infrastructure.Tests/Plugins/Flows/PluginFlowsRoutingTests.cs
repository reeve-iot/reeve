using System.Collections.Concurrent;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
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

    private readonly ITypeScopes scopes = Substitute.For<ITypeScopes>();
    private readonly PluginRegistry registry = PooledFactories.EmptyRegistry(TimeProvider.System);
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();

    public PluginFlowsRoutingTests()
    {
        scopes.OpenAsync(Arg.Any<PooledScopeRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<PooledScope>>(_ => throw new ReachedThePool());
    }

    private PluginFlows Build() => new(
        new PooledPluginFlows(scopes, instances, registry, TimeProvider.System, NullLogger<PooledPluginFlows>.Instance),
        registry);

    private PooledPluginFactory RegisterPooled(string? version = "2.1.0")
    {
        var declared = new PluginDeclaration(
            PluginDeclarationSchema.Current,
            new PluginFactoryDescriptor("Routed", "A routed type", PluginCategory.InputOutput, [], [], [], [], [], true),
            new PluginPartsDescriptor([], [], []));
        var factory = PooledFactories.FactoriesOver(new PooledBindings(), TimeProvider.System)
            .Create(TypeId, version, new PluginBuildRef.InDirectory(InstalledPath), declared);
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
                request.PluginTypeId == TypeId && request.Build == new PluginBuildRef.InDirectory(InstalledPath) && request.SubjectId == subject
                && request.Version == "2.1.0" && ReferenceEquals(request.Declared, registered.Declared)),
            Arg.Any<CancellationToken>());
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
            Arg.Is<PooledScopeRequest>(request => request.Build == new PluginBuildRef.InDirectory(InstalledPath) && request.SubjectId == instanceId),
            Arg.Any<CancellationToken>());
    }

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
