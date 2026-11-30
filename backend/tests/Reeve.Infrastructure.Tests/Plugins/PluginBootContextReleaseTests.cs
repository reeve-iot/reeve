using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginBootContextReleaseTests : IDisposable
{
    private const string FixtureProject = "PluginWithJsonState";
    private const string FixtureTypeId = "lazy-dependency";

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

    [Fact]
    public void A_boot_loaded_plugin_is_collectible_once_a_hot_install_replaces_it()
    {
        using var provider = BootProvider(out var contextName);
        var registry = provider.GetRequiredService<PluginRegistry>();
        provider.GetRequiredService<PluginLoadResult>();
        var bootAssembly = BootAssembly(contextName);
        IsServed(registry).Should().BeTrue("the plugin was loaded at boot");

        registry.TryRegister(ReplacementFactory(), PluginFactoryOrigin.HotNativeInstall, "2.0.0").Should().BeTrue();

        CollectUntilDead(bootAssembly).Should().BeTrue("nothing the host keeps may reach the version that was replaced");
        GC.KeepAlive(provider);
    }

    [Fact]
    public void A_boot_loaded_plugin_is_collectible_once_it_is_unregistered()
    {
        using var provider = BootProvider(out var contextName);
        var registry = provider.GetRequiredService<PluginRegistry>();
        provider.GetRequiredService<PluginLoadResult>();
        var bootAssembly = BootAssembly(contextName);

        registry.Unregister(FixtureTypeId).Should().BeTrue();

        CollectUntilDead(bootAssembly).Should().BeTrue("a plugin removed from the registry is not served again");
        GC.KeepAlive(provider);
    }

    [Fact]
    public void A_boot_loaded_plugin_stays_loaded_while_the_registry_still_serves_it()
    {
        using var provider = BootProvider(out var contextName);
        var registry = provider.GetRequiredService<PluginRegistry>();
        provider.GetRequiredService<PluginLoadResult>();
        var bootAssembly = BootAssembly(contextName);

        CollectUntilDead(bootAssembly, rounds: 5).Should().BeFalse("the registry is serving it");
        IsServed(registry).Should().BeTrue();
        GC.KeepAlive(provider);
    }

    [Fact]
    public async Task A_replaced_boot_factory_is_logged_by_the_recheck_as_collected()
    {
        var logger = new RecordingLogger<PluginRegistry>();
        var clock = new TimerCountingTimeProvider();
        var registry = RegistryOverBootFactory(logger, clock);

        registry.TryRegister(ReplacementFactory(), PluginFactoryOrigin.HotNativeInstall, "2.0.0").Should().BeTrue();
        for (var check = 1; check <= 3; check++)
        {
            await clock.AdvanceOnceCreatedAsync(check, TimeSpan.FromMilliseconds(50));
            if (check == 3) break;
            await Spin.UntilAsync(
                () => clock.TimersCreated > check || logger.Entries.Any(e => e.Message.Contains("Re-checked unloaded plugin ALC")),
                TimeSpan.FromSeconds(30));
            if (logger.Entries.Any(e => e.Message.Contains("Re-checked unloaded plugin ALC"))) break;
        }

        var entry = await logger.WaitForAsync("Re-checked unloaded plugin ALC", TimeSpan.FromSeconds(30));
        entry.Should().NotBeNull("the registry schedules the re-check when it lets go of a boot factory");
        entry!.Value.Level.Should().Be(LogLevel.Information);
        entry.Value.Message.Should().Contain("Collected: True");
    }

    [Fact]
    public async Task A_replaced_boot_factory_whose_context_holds_boot_only_parts_is_kept_by_design_and_never_rechecked()
    {
        var logger = new RecordingLogger<PluginRegistry>();
        var clock = new TimerCountingTimeProvider();
        var registry = RegistryOverBootFactory(logger, clock, bootOnlyPartsShareContext: true);

        registry.TryRegister(ReplacementFactory(), PluginFactoryOrigin.HotNativeInstall, "2.0.0").Should().BeTrue();

        var entry = await logger.WaitForAsync("stays loaded by design", TimeSpan.FromSeconds(30));
        entry.Should().NotBeNull("the registry names the context it deliberately keeps");
        entry!.Value.Level.Should().Be(LogLevel.Information);
        clock.TimersCreated.Should().Be(0, "no re-check is scheduled for a context kept on purpose");
        logger.Entries.Should().NotContain(e => e.Message.Contains("Re-checked unloaded plugin ALC") || e.Message.Contains("retained after"),
            "a context kept on purpose is not a leak to chase");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsServed(PluginRegistry registry) => registry.Find(FixtureTypeId) is not null;

    private static IPluginFactory ReplacementFactory()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(FixtureTypeId);
        return factory;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private PluginRegistry RegistryOverBootFactory(ILogger<PluginRegistry> logger, TimeProvider time, bool bootOnlyPartsShareContext = false)
    {
        var dir = StageFixture(out var contextName);
        var path = Path.Combine(dir, contextName + ".dll");
        var context = new PluginLoadContext(path, contextName);
        var assembly = context.LoadFromAssemblyPath(path);
        var factory = context.KeepAliveWith(
            (IPluginFactory)Activator.CreateInstance(assembly.GetType("PluginWithJsonState.JsonStateFactory")!)!);
        return new PluginRegistry(
            new Dictionary<string, IPluginFactory> { [FixtureTypeId] = factory }, new DiscoveryMatcherIndex([]),
            logger: logger, recheckDelay: TimeSpan.FromMilliseconds(50), timeProvider: time,
            bootOnlyPartContexts: bootOnlyPartsShareContext
                ? new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext> { [FixtureTypeId] = context }
                : new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ServiceProvider BootProvider(out string contextName)
    {
        var dir = StageFixture(out contextName);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        services.AddDbContext<ReeveDbContext>(o => o.UseInMemoryDatabase("boot_release_" + Guid.NewGuid().ToString("N")));
        services.AddSingleton(Options.Create(new PluginsOptions { PluginsDirectory = dir }));
        services.AddSingleton<Reeve.Application.Versioning.IHostRuntimeVersion>(Reeve.Application.Versioning.HostRuntimeVersion.Current);
        services.AddSingleton(Options.Create(new PluginOAuthOptions()));
        services.AddSingleton(Reeve.Tests.Shared.TestTypeRegistry.Create());
        services.AddNativePluginBoot(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        return services.BuildServiceProvider();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference BootAssembly(string contextName) =>
        new(AssemblyLoadContext.All.Single(c => c.Name == contextName)
            .Assemblies.Single(a => a.GetName().Name == FixtureProject));

    private static bool CollectUntilDead(WeakReference target, int rounds = 20)
    {
        for (var i = 0; i < rounds && target.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !target.IsAlive;
    }

    private string StageFixture(out string contextName)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", FixtureProject, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(fixturePath).Should().BeTrue($"fixture '{FixtureProject}' must be built at {fixturePath}");

        var dir = Path.Combine(Path.GetTempPath(), "reeve-boot-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);

        contextName = "Reeve.Plugins.BootRelease" + Guid.NewGuid().ToString("N");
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
        return dir;
    }
}
