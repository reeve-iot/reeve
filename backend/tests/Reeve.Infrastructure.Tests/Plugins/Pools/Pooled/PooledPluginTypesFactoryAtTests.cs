using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

public sealed class PooledPluginTypesFactoryAtTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "factory-at-" + Guid.NewGuid().ToString("N"));
    private readonly IPoolReplicas replicas = Substitute.For<IPoolReplicas>();

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void The_pooled_factory_the_registry_holds_at_that_path_is_selected_at_its_registered_version()
    {
        var directory = Stage("PluginForPool", "PluginForPool.dll", "pool-fixture");
        var assemblyPath = Path.Combine(directory, "PluginForPool.dll");
        var registry = PooledFactories.EmptyRegistry(TimeProvider.System);
        var registered = PooledFactories.FactoriesOver(replicas, Calls(), new PooledBindings(), TimeProvider.System)
            .Create("pool-fixture", "3.0.0", assemblyPath, PooledFactories.MinimalDeclaration);
        registry.TryRegister(registered, PluginFactoryOrigin.HotNativeInstall, "3.0.0").Should().BeTrue();

        var selection = Types(registry).FactoryAt("pool-fixture", assemblyPath);

        var selected = selection.Should().BeOfType<PooledTypeSelection.Selected>().Subject;
        selected.Factory.Should().BeSameAs(registered, "the registry's factory at that path is the one an instance runs");
        selected.Version.Should().Be("3.0.0");
    }

    [Fact]
    public void A_path_with_no_manifest_beside_it_is_refused_as_manifest_missing()
    {
        var directory = NewDirectory();

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("pool-fixture", Path.Combine(directory, "Orphan.dll"));

        var refused = selection.Should().BeOfType<PooledTypeSelection.Refused>().Subject;
        refused.Code.Should().Be("manifest_missing");
        refused.Problem.Should().Contain("Orphan.dll");
    }

    [Fact]
    public void A_manifest_that_declares_parts_only_is_refused_as_no_factory_declared_with_its_problem()
    {
        var directory = Stage("PluginWithTrigger", "PluginWithTrigger.dll", "trigger-only");

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("trigger-only", Path.Combine(directory, "PluginWithTrigger.dll"));

        selection.Should().Be(new PooledTypeSelection.Refused(
            "no_factory_declared",
            Reeve.Infrastructure.Plugins.Catalogue.NativePluginRefusals.NoFactoryDeclaredProblem("trigger-only", "2.0.0")));
    }

    [Fact]
    public void A_packed_install_whose_assembly_sits_under_a_framework_directory_is_selected_through_the_manifest_of_its_version_directory()
    {
        var assemblyPath = PackedInstalls.Stage(root, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", "pool-fixture");

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("pool-fixture", assemblyPath);

        var selected = selection.Should().BeOfType<PooledTypeSelection.Selected>().Subject;
        selected.Version.Should().Be("1.0.1");
        ((PooledPluginFactory)selected.Factory).AssemblyPath.Should().Be(assemblyPath);
    }

    [Fact]
    public void An_assembly_outside_every_plugin_root_is_refused_even_when_a_directory_above_it_holds_a_manifest()
    {
        var outer = NewDirectory();
        var pluginsRoot = Path.Combine(outer, "plugins");
        var assemblyPath = PackedInstalls.Stage(pluginsRoot, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", "pool-fixture");
        var outside = Path.Combine(outer, "elsewhere", "Orphan.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.Copy(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(assemblyPath))!, "reeve-plugin.json"), Path.Combine(outer, "reeve-plugin.json"));

        var selection = PooledFactories.TypesOver(
                replicas, Calls(), new PooledBindings(), TimeProvider.System, PooledFactories.EmptyRegistry(TimeProvider.System),
                new PluginsOptions { PluginsDirectory = pluginsRoot })
            .FactoryAt("pool-fixture", outside);

        selection.Should().BeOfType<PooledTypeSelection.Refused>().Which.Code.Should().Be("manifest_missing");
    }

    [Fact]
    public void A_manifest_nested_inside_a_version_directory_does_not_replace_the_manifest_the_scan_accepts()
    {
        var assemblyPath = PackedInstalls.Stage(root, Guid.NewGuid(), "1.0.1", "PluginForPool", "PluginForPool.dll", "pool-fixture");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(assemblyPath)!, "reeve-plugin.json"),
            """{"pluginTypeId":"pool-fixture","version":"9.9.9","dllAssetName":"PluginForPool.dll"}""");

        var selection = Types(PooledFactories.EmptyRegistry(TimeProvider.System)).FactoryAt("pool-fixture", assemblyPath);

        selection.Should().BeOfType<PooledTypeSelection.Selected>().Which.Version.Should().Be("1.0.1");
    }

    private PoolCalls Calls() => new(() => replicas);

    private PooledPluginTypes Types(PluginRegistry registry) =>
        PooledFactories.TypesOver(replicas, Calls(), new PooledBindings(), TimeProvider.System, registry, new PluginsOptions { PluginsDirectory = root });

    private string NewDirectory()
    {
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private string Stage(string fixture, string entryDll, string pluginTypeId)
    {
        var built = Path.GetDirectoryName(PoolFixtureAssemblies.PathOf(fixture))!;
        var directory = NewDirectory();
        foreach (var file in Directory.GetFiles(built))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        DeclaredManifests.Write(directory, Path.Combine(directory, entryDll), pluginTypeId, "2.0.0");
        return directory;
    }
}
