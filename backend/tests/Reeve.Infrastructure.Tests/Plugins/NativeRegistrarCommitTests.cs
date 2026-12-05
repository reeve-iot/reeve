using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class NativeRegistrarCommitTests : IDisposable
{
    private const string Version = "2.0.0";
    private const string FactoryTypeId = "lazy-dependency";
    private const string TriggerTypeId = "trigger-only";

    private readonly List<string> _dirs = [];
    private readonly PluginRegistry _registry = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task A_refused_commit_registers_nothing_and_says_it_was_superseded()
    {
        var dir = Stage("PluginWithLazyDependency", "PluginWithLazyDependency.dll", FactoryTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, _ => false, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().BeOfType<CallResult.Cancelled>();
        outcome.DeclineReason.Should().Be("superseded");
        _registry.IsLoaded(FactoryTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_refused_commit_leaves_the_incumbent_factory_and_the_instanceless_marker_unchanged()
    {
        var dir = Stage("PluginWithLazyDependency", "PluginWithLazyDependency.dll", FactoryTypeId);
        await Registrar().RegisterFromDirectoryAsync(dir, "1.0.0", CancellationToken.None);
        _registry.MarkInstanceless(FactoryTypeId, "1.0.0");

        await Registrar().RegisterFromDirectoryAsync(dir, Version, _ => false, CancellationToken.None);

        _registry.FindRegistered(FactoryTypeId)!.Version.Should().Be("1.0.0");
        _registry.IsInstanceless(FactoryTypeId, "1.0.0").Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_commit_does_not_mark_an_instanceless_type()
    {
        var dir = Stage("PluginWithTrigger", "PluginWithTrigger.dll", TriggerTypeId);

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, _ => false, CancellationToken.None);

        outcome.Result.Should().BeOfType<CallResult.Cancelled>();
        _registry.IsInstanceless(TriggerTypeId).Should().BeFalse();
    }

    [Fact]
    public async Task A_commit_that_runs_registers_inside_the_write_and_not_before()
    {
        var dir = Stage("PluginWithLazyDependency", "PluginWithLazyDependency.dll", FactoryTypeId);
        bool? loadedBeforeWrite = null;

        var outcome = await Registrar().RegisterFromDirectoryAsync(dir, Version, write =>
        {
            loadedBeforeWrite = _registry.IsLoaded(FactoryTypeId);
            write();
            return true;
        }, CancellationToken.None);

        loadedBeforeWrite.Should().BeFalse();
        outcome.Registered.Should().BeTrue();
        _registry.FindRegistered(FactoryTypeId)!.Version.Should().Be(Version);
    }

    [Fact]
    public async Task A_commit_that_runs_marks_an_instanceless_type()
    {
        var dir = Stage("PluginWithTrigger", "PluginWithTrigger.dll", TriggerTypeId);

        await Registrar().RegisterFromDirectoryAsync(dir, Version, write => { write(); return true; }, CancellationToken.None);

        _registry.IsInstanceless(TriggerTypeId, Version).Should().BeTrue();
    }

    private NativeRegistrar Registrar() =>
        new(new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<IServiceScopeFactory>(),
                Options.Create(new PluginsOptions()),
                Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>())),
            _registry, NullLogger<NativeRegistrar>.Instance, new FakeTargetableTypes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            bootLedger: new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger(),
            blockRegistry: new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []), alertSubscribers: new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots(),
            pooledParts: Pools.Pooled.PooledPartsRig.RegistrarOver(
                _paths, new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []), new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger(),
                Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots()));

    private readonly Pools.Pooled.FakeAssemblyPaths _paths = new();

    private string Stage(string fixture, string entryDll, string pluginTypeId)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(built).Should().BeTrue($"the fixture must be built at {built}");

        var dir = Path.Combine(Path.GetTempPath(), "native-registrar-commit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        foreach (var file in Directory.GetFiles(built))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);

        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{Version}}",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{entryDll}}"
            }
            """);
        Reeve.Tests.Shared.DeclaredManifests.Declare(Path.Combine(dir, InstalledPluginManifest.FileName));
        _paths.Select(pluginTypeId, new PluginAssemblyPathSelection.Resolved(Path.GetFullPath(Path.Combine(dir, entryDll)), Version, false));
        return dir;
    }
}
