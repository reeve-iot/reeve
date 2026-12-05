using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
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
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_instance_starts_in_the_pool_after_the_plugin_is_installed_again_under_a_new_installation_directory(bool reinstalledDirectoryCreatedFirst)
    {
        var options = new PluginsOptions { PluginsDirectory = root };
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        var calls = new PoolCalls(() => replicas);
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
            Options.Create(options), PinnedTo(reinstalledId), Reeve.Application.Versioning.HostRuntimeVersion.Current,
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
        var catalogue = NativeCatalogues.Over(new PluginsOptions { PluginsDirectory = root }, PinnedTo(recorded));

        var scan = catalogue.Scan(
            new Dictionary<string, string?> { [TypeId] = Version },
            new Dictionary<string, Guid> { [TypeId] = recorded });

        scan.Entries.Should().ContainSingle().Which.DirectoryPath
            .Should().Be(Path.Combine(root, recorded.ToString("D"), Version));
    }

    private static IServiceScopeFactory PinnedTo(Guid repositoryId)
    {
        var database = "reinstall-" + Guid.NewGuid().ToString("N");
        var provider = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(builder => builder.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.PluginInstallations.Add(new PluginInstallation(repositoryId, TypeId, Version, Guid.NewGuid(), DateTimeOffset.UtcNow));
            db.SaveChanges();
        }
        return provider.GetRequiredService<IServiceScopeFactory>();
    }
}
