using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDirectoriesInUseTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "in-use-" + Guid.NewGuid().ToString("N"));
    private readonly IPluginInstanceManager instances = Substitute.For<IPluginInstanceManager>();
    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();
    private readonly PooledPartsRig partsRig = new();

    public PluginDirectoriesInUseTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        partsRig.Dispose();
        Directory.Delete(root, recursive: true);
    }

    private string Version(string name)
    {
        var directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "Plugin.dll"), [1, 2, 3]);
        return directory;
    }

    private static string DllIn(string directory) => Path.Combine(directory, "Plugin.dll");

    private PluginDirectoriesInUse Over(PooledPartsRegistrar parts, PooledScopes scopes, PluginRegistry? registry = null) =>
        new(instances, registry ?? PooledFactories.EmptyRegistry(TimeProvider.System), parts, scopes);

    private PluginDirectoriesInUse Over(PooledPartsRegistrar parts, PluginRegistry? registry = null) =>
        Over(parts, UnusedScopes(), registry);

    private PooledScopes UnusedScopes() => ScopeRig.IdleScopes(replicas);

    private static bool Holds(PluginDirectoriesInUse inUse, string versionDirectory) =>
        PluginVersionPruner.IsInUse(Path.GetFullPath(versionDirectory), inUse.Snapshot());

    [Fact]
    public void A_running_instance_keeps_its_directory()
    {
        var running = Version("1.0.0");
        var idle = Version("1.1.0");
        instances.GetLoadedAssemblyPaths().Returns([DllIn(running)]);
        var inUse = Over(partsRig.Registrar());

        Holds(inUse, running).Should().BeTrue();
        Holds(inUse, idle).Should().BeFalse();
    }

    [Fact]
    public void A_registered_type_keeps_its_directory()
    {
        var registered = Version("2.0.0");
        var idle = Version("2.1.0");
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        var factory = PooledFactories.FactoriesOver(replicas, new PoolCalls(() => replicas, TestPoolLaunches.Child()), new PooledBindings(), TimeProvider.System)
            .Create("pool-fixture", "2.0.0", DllIn(registered), PooledFactories.MinimalDeclaration);
        registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, "2.0.0").Should().BeTrue();
        var inUse = Over(partsRig.Registrar(), registry);

        Holds(inUse, registered).Should().BeTrue();
        Holds(inUse, idle).Should().BeFalse();
    }

    [Fact]
    public void A_current_parts_owner_keeps_its_directory()
    {
        var owned = Version("3.0.0");
        var idle = Version("3.1.0");
        var owner = partsRig.Owner(path: DllIn(owned));
        var inUse = Over(partsRig.Registrar([owner]));

        Holds(inUse, owned).Should().BeTrue();
        Holds(inUse, idle).Should().BeFalse();
    }

    [Fact]
    public void A_directory_no_entry_scope_or_factory_holds_is_not_kept()
    {
        var unheld = Version("6.0.0");

        var inUse = Over(partsRig.Registrar());

        Holds(inUse, unheld).Should().BeFalse();
        inUse.Snapshot().Should().NotContain(Path.TrimEndingDirectorySeparator(Path.GetFullPath(unheld)));
    }

    [Fact]
    public async Task An_open_scope_keeps_its_directory_until_it_closes()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var held = Version("4.0.0");
        var inUse = Over(partsRig.Registrar(), rig.Scopes);

        var scope = await rig.OpenAsync(rig.RequestFor(assemblyPath: DllIn(held)));

        Holds(inUse, held).Should().BeTrue();

        await ScopeRig.CloseAsync(scope);

        Holds(inUse, held).Should().BeFalse();
    }

    [Fact]
    public async Task A_scope_of_a_lost_replica_releases_its_directory()
    {
        await using var rig = await ScopeRig.StartAsync(ScopeSource.Connecting);
        var held = Version("5.0.0");
        var inUse = Over(partsRig.Registrar(), rig.Scopes);
        await rig.OpenAsync(rig.RequestFor(assemblyPath: DllIn(held)));
        Holds(inUse, held).Should().BeTrue("the precondition: the scope is open");

        rig.Bindings.UnbindReplica(rig.Replica.ReplicaId);

        Holds(inUse, held).Should().BeFalse();
    }
}
