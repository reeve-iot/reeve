using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Supervision;

public sealed class SupervisedOwnershipTests
{
    private const string Type = "fixture.plugin";

    [Fact]
    public async Task A_start_of_a_row_the_supervisor_does_not_know_yet_never_falls_back_to_the_session_or_the_process()
    {
        var factory = PooledFactories.FactoriesOver(new PooledBindings(), TimeProvider.System)
            .Create(Type, "1.0.0", new PluginBuildRef.InDirectory("/plugins/Plugin.dll"), PooledFactories.MinimalDeclaration);
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase) { [Type] = factory },
            new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [Type] = "1.0.0" });
        var rows = Substitute.For<IPluginInstanceRowStore>();
        rows.LoadForStartAsync(Arg.Any<Guid>(), Arg.Any<PluginConfig?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PluginInstanceRow?>(new PluginInstanceRow(Type, true, 1)));
        var pooled = Substitute.For<IPooledInstances>();
        pooled.Owns(Arg.Any<Guid>()).Returns(false);
        var manager = SupervisionManagers.Build(TestPluginRuntimeRecords.Create(), pooled, registry: registry, rows: rows);
        var instance = Guid.NewGuid();

        var started = await manager.StartInstanceWithResultAsync(instance, CancellationToken.None);

        started.Should().BeOfType<CallResult.NotApplicable>();
        pooled.Received().Ensure();
        manager.IsInstanceRunning(instance).Should().BeFalse();
        ((IPluginFaultSnapshot)manager).StandingFaults().Should().BeEmpty();
    }
}
