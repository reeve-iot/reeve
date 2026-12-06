using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginLoadContextLifetimeTests : IDisposable
{
    private const string FixtureProject = "PluginWithLazyDependency";
    private const string FixtureTypeId = "lazy-dependency";
    private const string PrivateDependency = "Newtonsoft.Json";

    private readonly List<string> _tempDirs = new();

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static TheoryData<string> BootLaneProducts =>
        new() { "factory", "workflow-block-registration", "trigger-registration", "alert-subscriber" };

    [Theory]
    [MemberData(nameof(BootLaneProducts))]
    public void A_boot_lane_product_can_load_a_private_dependency_after_the_loader_is_collected(string product)
    {
        var (dir, contextName) = StageFixture();
        var firstCall = LoadKeepingOnly(dir, product);

        CollectUnreachableContexts();

        PrivateDependencyIsLoadedIn(contextName).Should().BeFalse("the first call below must be the one that loads it");
        firstCall.Should().NotThrow();
        PrivateDependencyIsLoadedIn(contextName).Should().BeTrue();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Action LoadKeepingOnly(string dir, string product)
    {
        var (factories, _, blocks, alertSubscribers, triggers, _) = NewLoader().Load(dir);
        switch (product)
        {
            case "factory":
            {
                var factory = factories[FixtureTypeId];
                return () => factory.Create(Guid.NewGuid(), new Dictionary<string, string>(), Substitute.For<IPluginHostServices>());
            }
            case "workflow-block-registration":
            {
                var block = blocks.Single();
                return () => block.GetWorkflowBlockFactories().Single().Create();
            }
            case "trigger-registration":
            {
                var trigger = triggers.Single();
                return () => trigger.GetTriggerPluginFactories();
            }
            case "alert-subscriber":
            {
                var subscriber = alertSubscribers.Single();
                return () => Activator.CreateInstance(subscriber.Type);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(product), product, null);
        }
    }

    [Fact]
    public void A_hot_registered_factory_can_load_a_private_dependency_after_the_loader_is_collected()
    {
        var (dir, contextName) = StageFixture();
        var loaded = NewLoader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);
        loaded.Factory.Should().NotBeNull($"the hot lane declined it: {loaded.DeclineReason}");

        CollectUnreachableContexts();

        PrivateDependencyIsLoadedIn(contextName).Should().BeFalse("the first call below must be the one that loads it");
        var firstCall = () => loaded.Factory!.Create(
            Guid.NewGuid(), new Dictionary<string, string>(), Substitute.For<IPluginHostServices>());
        firstCall.Should().NotThrow();
        PrivateDependencyIsLoadedIn(contextName).Should().BeTrue();
    }

    [Fact]
    public void A_hot_loaded_block_kept_for_a_swap_can_load_a_private_dependency_after_the_loader_is_collected()
    {
        var (dir, contextName) = StageFixture();
        var firstCall = HotLoadKeepingOnlyTheBlock(dir);

        CollectUnreachableContexts();

        PrivateDependencyIsLoadedIn(contextName).Should().BeFalse("the first call below must be the one that loads it");
        firstCall.Should().NotThrow();
        PrivateDependencyIsLoadedIn(contextName).Should().BeTrue();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Action HotLoadKeepingOnlyTheBlock(string dir)
    {
        var block = NewLoader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!).Blocks.Single();
        return () => block.Create();
    }

    [Fact]
    public void A_context_whose_products_are_all_unreachable_is_still_unloaded()
    {
        var (dir, contextName) = StageFixture();
        var context = LoadAndDropEverything(dir, contextName);

        for (var i = 0; i < 20 && context.IsAlive; i++)
            CollectUnreachableContexts();

        context.IsAlive.Should().BeFalse();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadAndDropEverything(string dir, string contextName)
    {
        var result = NewLoader().Load(dir);
        result.Factories.Should().ContainKey(FixtureTypeId);
        return new WeakReference(AssemblyLoadContext.All.Single(c => c.Name == contextName));
    }

    [Fact]
    public void The_install_probe_does_not_keep_the_artifact_loaded_once_collected()
    {
        var (dir, contextName) = StageFixture();
        InspectRepeatedly(Path.Combine(dir, contextName + ".dll"), times: 5);

        for (var i = 0; i < 20 && LoadedFrom(dir) > 0; i++)
            CollectUnreachableContexts();

        LoadedFrom(dir).Should().Be(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InspectRepeatedly(string dll, int times)
    {
        var loader = NewLoader();
        for (var i = 0; i < times; i++)
            loader.InspectNativeRegistration(dll).Inspected.Should().BeTrue();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoadedFrom(string dir) =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Count(a => !a.IsDynamic && a.Location.StartsWith(dir, StringComparison.Ordinal));

    private static void CollectUnreachableContexts()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool PrivateDependencyIsLoadedIn(string contextName) =>
        AssemblyLoadContext.GetLoadContext(
                AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == FixtureProject && IsFrom(a, contextName)))!
            .Assemblies.Any(a => a.GetName().Name == PrivateDependency);

    private static bool IsFrom(System.Reflection.Assembly assembly, string contextName) =>
        string.Equals(Path.GetFileNameWithoutExtension(assembly.Location), contextName, StringComparison.Ordinal);

    private static PluginLoader NewLoader() =>
        new(NullLogger<PluginLoader>.Instance, EmptyInstallRecords.Scopes(),
            Options.Create(new PluginsOptions()), Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(EmptyInstallRecords.Scopes()));

    private (string Directory, string ContextName) StageFixture()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", FixtureProject, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(fixturePath).Should().BeTrue($"fixture '{FixtureProject}' must be built at {fixturePath}");

        var dir = Path.Combine(Path.GetTempPath(), "reeve-alc-lifetime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);

        var contextName = "Reeve.Plugins.LazyDependency" + Guid.NewGuid().ToString("N");
        var entryDll = contextName + ".dll";
        File.Move(Path.Combine(dir, FixtureProject + ".dll"), Path.Combine(dir, entryDll));
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{FixtureTypeId}}",
              "version": "1.0.0",
              "displayName": "{{FixtureTypeId}}",
              "loader": "native",
              "dllAssetName": "{{entryDll}}"
            }
            """);
        return (dir, contextName);
    }
}
