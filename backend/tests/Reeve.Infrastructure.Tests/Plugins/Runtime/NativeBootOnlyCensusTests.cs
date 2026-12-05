using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class NativeBootOnlyCensusTests : IDisposable
{
    private const string Version = "2.0.0";

    private readonly List<string> _dirs = [];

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
    public void The_census_calls_no_block_Create_endpoint_map_trigger_registration_or_subscriber()
    {
        var result = Load("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");

        var context = AssemblyLoadContext.GetLoadContext(result.Factory!.GetType().Assembly)!;

        context.Assemblies.Select(a => a.GetName().Name).Should().NotContain("Newtonsoft.Json");
    }

    [Fact]
    public void A_declined_load_declares_no_boot_only_parts()
    {
        var result = Load("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "some-other-type", describable: false);

        result.Factory.Should().BeNull();
        result.DeclineReason.Should().Be("plugin_type_id_mismatch");
        result.BootOnlyParts.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public void An_artifact_with_blocks_triggers_and_alert_subscribers_names_no_boot_only_kind_because_its_parts_run_in_the_pool()
    {
        var result = Load("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");

        result.BootOnlyParts.Should().Be(BootOnlyPartKinds.None);
        result.PooledOwner!.Declared.Parts.AlertSubscribers.Should().NotBeEmpty();
    }

    [Fact]
    public void A_factory_with_discovery_matchers_and_no_other_part_names_no_kind_and_carries_its_matchers()
    {
        var result = Load("PluginWithDiscoveryMatcher", "PluginWithDiscoveryMatcher.dll", "discovery-matcher-fixture");

        result.BootOnlyParts.Should().Be(BootOnlyPartKinds.None);
        result.Matchers.Should().ContainSingle().Which.PluginTypeId.Should().Be("discovery-matcher-fixture");
    }

    [Fact]
    public void A_factory_without_boot_only_parts_names_none()
    {
        var result = Load("PluginWithConfigSchema", "Reeve.Plugins.ConfigSchemaFixture.dll", "config-schema-fixture");

        result.BootOnlyParts.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public void A_complete_load_says_nothing_is_missing()
    {
        var result = Load("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");

        result.PartialLoad.Should().BeNull();
    }

    [Theory]
    [InlineData("PluginWithLazyDependency.LazyDependencyBlocks", BootOnlyPartKinds.WorkflowBlocks)]
    [InlineData("PluginWithLazyDependency.LazyDependencyTriggers", BootOnlyPartKinds.Triggers)]
    [InlineData("PluginWithLazyDependency.LazyDependencyAlertSubscriber", BootOnlyPartKinds.AlertSubscribers)]
    [InlineData("PluginWithLazyDependency.LazyDependencyFactory", BootOnlyPartKinds.None)]
    public void BootOnlyPartKindsOf_names_the_kind_of_each_part_type(string typeName, BootOnlyPartKinds expected)
    {
        var dir = StageFixture("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var dllPath = Path.Combine(dir, "PluginWithLazyDependency.dll");
        var context = new PluginLoadContext(dllPath, "census-" + Guid.NewGuid().ToString("N"));

        try
        {
            var assembly = context.LoadFromAssemblyPath(dllPath);
            var type = assembly.GetType(typeName)!;

            PluginFactoryDiscovery.BootOnlyPartKindsOf([type]).Should().Be(expected);
        }
        finally
        {
            context.Unload();
        }
    }

    [Theory]
    [InlineData("PluginWithLazyDependency.LazyDependencyBlocks", true)]
    [InlineData("PluginWithLazyDependency.LazyDependencyTriggers", true)]
    [InlineData("PluginWithLazyDependency.LazyDependencyAlertSubscriber", true)]
    [InlineData("PluginWithLazyDependency.LazyDependencyFactory", false)]
    [InlineData("PluginWithLazyDependency.LazyDependencyRegistration", false)]
    public void IsBootOnlyPartType_recognises_the_three_boot_only_kinds(string typeName, bool expected)
    {
        var dir = StageFixture("PluginWithLazyDependency", "PluginWithLazyDependency.dll", "lazy-dependency");
        var dllPath = Path.Combine(dir, "PluginWithLazyDependency.dll");
        var context = new PluginLoadContext(dllPath, "census-" + Guid.NewGuid().ToString("N"));

        try
        {
            var assembly = context.LoadFromAssemblyPath(dllPath);
            var type = assembly.GetType(typeName)!;

            PluginFactoryDiscovery.IsBootOnlyPartType(type).Should().Be(expected);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void IsBootOnlyPartType_refuses_the_interfaces_themselves()
    {
        PluginFactoryDiscovery.IsBootOnlyPartType(typeof(ReeveWorkflow.Abstractions.IWorkflowBlockRegistration)).Should().BeFalse();
        PluginFactoryDiscovery.IsBootOnlyPartType(typeof(ITriggerPluginRegistration)).Should().BeFalse();
    }

    private PluginLoader.NativeFactoryLoadResult Load(string fixture, string entryDll, string pluginTypeId, bool describable = true)
    {
        var dir = StageFixture(fixture, entryDll, pluginTypeId, describable);
        return Loader().LoadInstalledNativeFactory(InstalledPluginManifest.TryRead(dir)!);
    }

    private static PluginLoader Loader(Microsoft.Extensions.Logging.ILogger<PluginLoader>? logger = null) =>
        new(logger ?? NullLogger<PluginLoader>.Instance,
            Substitute.For<IServiceScopeFactory>(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>()));

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "native-boot-only-census-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private string StageFixture(string fixture, string entryDll, string pluginTypeId, bool describable = true)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(built).Should().BeTrue($"the fixture must be built at {built}");

        var dir = NewDir();
        foreach (var file in Directory.GetFiles(built))
        {
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);
        }

        WriteManifest(dir, pluginTypeId, entryDll, describable);
        return dir;
    }

    private static void WriteManifest(string dir, string pluginTypeId, string entryDll, bool describable)
    {
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{Version}}",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{entryDll}}"
            }
            """);
        var manifestPath = Path.Combine(dir, InstalledPluginManifest.FileName);
        if (describable)
            Reeve.Tests.Shared.DeclaredManifests.Declare(manifestPath);
        else
            Reeve.Tests.Shared.DeclaredManifests.DeclareEmpty(manifestPath);
    }
}
