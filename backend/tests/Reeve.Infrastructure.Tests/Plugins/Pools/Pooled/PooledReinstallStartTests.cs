using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledReinstallStartTests : IDisposable
{
    private const string TypeId = "pool-fixture";
    private const string Version = "1.0.1";
    private const int StaleInstallations = 8;

    private readonly string root = Path.Combine(Path.GetTempPath(), "reinstall-" + Guid.NewGuid().ToString("N"));
    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_instance_starts_in_the_pool_after_the_plugin_is_installed_again_under_a_new_installation_directory(bool reinstalledDirectoryCreatedFirst)
    {
        var options = new PluginsOptions { PluginsDirectory = root };
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        var calls = new PoolCalls(() => replicas, TestPoolLaunches.Child());
        var factories = PooledFactories.FactoriesOver(replicas, calls, new PooledBindings(), TimeProvider.System, options);
        var types = PooledFactories.TypesOver(replicas, calls, new PooledBindings(), TimeProvider.System, registry, options);

        var reinstalledId = Guid.NewGuid();
        var reinstalledPath = Path.Combine(root, reinstalledId.ToString("D"), Version, TestBuildOutput.FixtureTargetFramework, "PluginForPool.dll");
        var reinstalled = factories.Create(TypeId, Version, reinstalledPath, PooledFactories.MinimalDeclaration);

        void Stale()
        {
            foreach (var _ in Enumerable.Range(0, StaleInstallations))
            {
                var stalePath = PackedInstalls.Stage(root, Guid.NewGuid(), Version, "PluginForPool", "PluginForPool.dll", TypeId);
                registry.TryRegister(
                    factories.Create(TypeId, Version, stalePath, PooledFactories.MinimalDeclaration),
                    PluginFactoryOrigin.HotNativeInstall, Version).Should().BeTrue();
            }
        }

        if (reinstalledDirectoryCreatedFirst)
            PackedInstalls.Stage(root, reinstalledId, Version, "PluginForPool", "PluginForPool.dll", TypeId);
        Stale();
        if (!reinstalledDirectoryCreatedFirst)
            PackedInstalls.Stage(root, reinstalledId, Version, "PluginForPool", "PluginForPool.dll", TypeId);
        registry.TryRegister(reinstalled, PluginFactoryOrigin.HotNativeInstall, Version).Should().BeTrue();

        var resolved = new InstalledAssemblyPaths(
            Options.Create(options), EmptyInstallRecords.Scopes(TypeId, Version, reinstalledId), Reeve.Application.Versioning.HostRuntimeVersion.Current,
            NullLogger<InstalledAssemblyPaths>.Instance).Resolve(TypeId);

        var path = resolved.Should().BeOfType<PluginAssemblyPathSelection.Resolved>().Subject.Path;
        path.Should().Be(reinstalledPath, "the install record names the installation whose directory runs");
        var selection = types.FactoryAt(TypeId, path);
        selection.Should().BeOfType<PooledTypeSelection.Selected>().Which.Factory
            .Should().BeSameAs(registry.FindRegistered(TypeId)!.Factory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Boot_registers_the_directory_of_the_recorded_installation_when_another_installation_holds_the_same_version(bool recordedCreatedFirst)
    {
        var recorded = Guid.NewGuid();
        if (recordedCreatedFirst)
            PackedInstalls.Stage(root, recorded, Version, "PluginForPool", "PluginForPool.dll", TypeId);
        foreach (var _ in Enumerable.Range(0, StaleInstallations))
            PackedInstalls.Stage(root, Guid.NewGuid(), Version, "PluginForPool", "PluginForPool.dll", TypeId);
        if (!recordedCreatedFirst)
            PackedInstalls.Stage(root, recorded, Version, "PluginForPool", "PluginForPool.dll", TypeId);
        var catalogue = NativeCatalogues.Over(new PluginsOptions { PluginsDirectory = root }, EmptyInstallRecords.Scopes(TypeId, Version, recorded));

        var scan = catalogue.Scan(
            new Dictionary<string, string?> { [TypeId] = Version },
            new Dictionary<string, Guid> { [TypeId] = recorded });

        scan.Entries.Should().ContainSingle().Which.DirectoryPath
            .Should().Be(Path.Combine(root, recorded.ToString("D"), Version));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Boot_and_the_resolver_choose_the_same_directory_when_a_bundled_root_and_the_install_root_hold_the_same_version(bool bundledCreatedFirst)
    {
        var bundledRoot = Path.Combine(root, "bundled");
        var installRoot = Path.Combine(root, "install");
        var recorded = Guid.NewGuid();
        if (bundledCreatedFirst)
            PackedInstalls.Stage(bundledRoot, Guid.NewGuid(), Version, "PluginForPool", "PluginForPool.dll", TypeId);
        PackedInstalls.Stage(installRoot, recorded, Version, "PluginForPool", "PluginForPool.dll", TypeId);
        if (!bundledCreatedFirst)
            PackedInstalls.Stage(bundledRoot, Guid.NewGuid(), Version, "PluginForPool", "PluginForPool.dll", TypeId);
        var options = new PluginsOptions { PluginsDirectory = bundledRoot, CustomPluginsDirectory = installRoot };
        var records = EmptyInstallRecords.Scopes(TypeId, Version, recorded);
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        var calls = new PoolCalls(() => replicas, TestPoolLaunches.Child());
        var factories = PooledFactories.FactoriesOver(replicas, calls, new PooledBindings(), TimeProvider.System, options);
        var types = PooledFactories.TypesOver(replicas, calls, new PooledBindings(), TimeProvider.System, registry, options);

        var booted = NativeCatalogues.Over(options, records)
            .Scan(new Dictionary<string, string?> { [TypeId] = Version }, new Dictionary<string, Guid> { [TypeId] = recorded })
            .Entries.Should().ContainSingle().Subject;
        registry.TryRegister(factories.Create(booted), PluginFactoryOrigin.HotNativeInstall, Version).Should().BeTrue();

        var resolved = new InstalledAssemblyPaths(
            Options.Create(options), records, Reeve.Application.Versioning.HostRuntimeVersion.Current,
            NullLogger<InstalledAssemblyPaths>.Instance).Resolve(TypeId);

        var path = resolved.Should().BeOfType<PluginAssemblyPathSelection.Resolved>().Subject.Path;
        Path.GetDirectoryName(Path.GetDirectoryName(path)).Should().Be(booted.DirectoryPath, "boot and the resolver choose one directory");
        booted.DirectoryPath.Should().Be(Path.Combine(installRoot, recorded.ToString("D"), Version));
        types.FactoryAt(TypeId, path).Should().BeOfType<PooledTypeSelection.Selected>().Which.Factory
            .Should().BeSameAs(registry.FindRegistered(TypeId)!.Factory);
    }
}
