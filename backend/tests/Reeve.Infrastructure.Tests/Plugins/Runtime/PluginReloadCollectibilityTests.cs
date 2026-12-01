using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Automations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginReloadCollectibilityTests : PluginInstanceManagerExitTestCore
{
    private const string Fixture = "PluginWithJsonState/PluginWithJsonState";

    private readonly string _databaseName = "pim_collect_" + Guid.NewGuid().ToString("N");

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName));
        services.AddScoped(_ => _audit);
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<PluginSensitiveConfigMigrator>();
        services.AddScoped(provider => Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();

    [Fact]
    public async Task A_reload_leaves_the_replaced_plugins_context_collectible()
    {
        var (manager, replaced) = await StartedPluginAsync();

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        CollectUntilDead(replaced).Should().BeTrue("nothing the host keeps may reach the context that was replaced");
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task A_stop_leaves_the_stopped_plugins_context_collectible()
    {
        var (manager, stopped) = await StartedPluginAsync();

        await manager.StopInstanceAsync(_instanceId, default);

        CollectUntilDead(stopped).Should().BeTrue("a plugin that was stopped is not coming back in this context");
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task A_replaced_context_still_held_when_the_wait_ends_is_checked_again_and_logged()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var (manager, _) = await StartedPluginAsync(logger);
        var held = HeldAssembly(_instanceId);

        var seen = clock.TimersCreated;
        var reload = manager.ReloadPluginInstanceAsync(_instanceId, default);
        while (!reload.IsCompleted)
        {
            var parked = clock.WaitForTimersAsync(++seen);
            if (await Task.WhenAny(reload, parked) == reload) break;
            await parked;
            clock.Advance(manager.UnloadWait);
        }
        await reload;

        var entry = await logger.WaitForAsync("Plugin ALC unload wait ended", TimeSpan.FromSeconds(30));
        entry.Should().NotBeNull("the initial wait ends before delayed checks begin");
        entry!.Value.Level.Should().Be(LogLevel.Debug);
        entry.Value.Message.Should().Contain("Collected: False");
        (await logger.WaitForAsync("Scheduled plugin ALC unload re-check", TimeSpan.FromSeconds(5)))
            .Should().NotBeNull("the wait-end message alone does not prove a timer was scheduled");
        var rechecked = await AdvanceUntilLoggedAsync(clock, logger, "retained after");
        rechecked.Should().NotBeNull("the scheduled re-check must run and report its outcome");
        rechecked!.Value.Level.Should().Be(LogLevel.Warning);
        GC.KeepAlive(held);
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task A_stopped_instances_context_is_checked_again_and_reported_collected()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var (manager, _) = await StartedPluginAsync(logger);

        await manager.StopInstanceAsync(_instanceId, default);

        (await logger.WaitForAsync("Scheduled plugin ALC unload re-check", TimeSpan.FromSeconds(5)))
            .Should().NotBeNull("a stop unloads the context, so it must also schedule the check");
        var entry = await AdvanceUntilLoggedAsync(clock, logger, "Re-checked unloaded plugin ALC");
        entry.Should().NotBeNull("the scheduled check must run and report its outcome");
        entry!.Value.Level.Should().Be(LogLevel.Information);
        entry.Value.Message.Should().Contain("Collected: True");
        GC.KeepAlive(manager);
    }

    [Fact]
    public async Task A_stopped_instances_context_the_host_still_holds_is_reported_retained()
    {
        var logger = new RecordingLogger<PluginInstanceManager>();
        var clock = new TimerCountingTimeProvider();
        ManagerTimeProvider = clock;
        var (manager, _) = await StartedPluginAsync(logger);
        var held = HeldAssembly(_instanceId);

        await manager.StopInstanceAsync(_instanceId, default);

        var entry = await AdvanceUntilLoggedAsync(clock, logger, "retained after");
        entry.Should().NotBeNull("a context still reachable at the last check is reported, not forgotten");
        entry!.Value.Level.Should().Be(LogLevel.Warning);
        GC.KeepAlive(held);
        GC.KeepAlive(manager);
    }

    private static async Task<(LogLevel Level, string Message)?> AdvanceUntilLoggedAsync(
        TimerCountingTimeProvider clock, RecordingLogger<PluginInstanceManager> logger, string fragment)
    {
        for (var pass = 0; pass < 8; pass++)
        {
            var created = clock.TimersCreated;
            clock.Advance(UnloadRecheck.DefaultSchedule[^1]);
            var logged = logger.WaitForAsync(fragment, TimeSpan.FromSeconds(30));
            await Task.WhenAny(logged, clock.WaitForTimersAsync(created + 1));
            if (logged.IsCompleted) return await logged;
            if (FindLogged(logger, fragment) is { } entry) return entry;
        }

        return null;
    }

    private static (LogLevel Level, string Message)? FindLogged(RecordingLogger<PluginInstanceManager> logger, string fragment) =>
        logger.Entries.Where(entry => entry.Message.Contains(fragment, StringComparison.Ordinal))
            .Select(entry => ((LogLevel Level, string Message)?)entry).FirstOrDefault();

    [Fact]
    public async Task A_boot_factory_instance_leaves_the_boot_context_collectible_once_replaced()
    {
        var (manager, boot) = await StartedOnBootFactoryAsync();

        await manager.StopInstanceAsync(_instanceId, default);
        Registry.TryRegister(ReplacementFactory(), PluginFactoryOrigin.HotNativeInstall, "4.0.0").Should().BeTrue();

        CollectUntilDead(boot).Should().BeTrue("what the instance serialized must not stay cached against the boot context");
        GC.KeepAlive(manager);
    }

    private static IPluginFactory ReplacementFactory()
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(TypeId);
        return factory;
    }

    private async Task<(PluginInstanceManager Manager, WeakReference Assembly)> StartedOnBootFactoryAsync()
    {
        Assert.SkipUnless(File.Exists(FixtureDll(Fixture)), "fixture DLLs not built in this configuration");
        AddInstanceRow(installed: false);
        var manager = NewManager(registryFactory: LoadBootFactory(out var assembly));
        await manager.StartInstanceAsync(_instanceId, default);
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        return (manager, assembly);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IPluginFactory LoadBootFactory(out WeakReference assembly)
    {
        var dir = Path.Combine(_root, "boot");
        Directory.CreateDirectory(dir);
        foreach (var dll in Directory.GetFiles(FixtureOut("PluginWithJsonState"), "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);
        var path = Path.Combine(dir, "PluginWithJsonState.dll");
        var context = new PluginLoadContext(path, "Plugin.BootFallback." + Guid.NewGuid().ToString("N"));
        var loaded = context.LoadFromAssemblyPath(path);
        assembly = new WeakReference(loaded);
        return context.KeepAliveWith((IPluginFactory)Activator.CreateInstance(loaded.GetType("PluginWithJsonState.JsonStateFactory")!)!);
    }

    private void AddInstanceRow(bool installed)
    {
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);
        db.PluginInstances.Add(new PluginInstance(_instanceId, TypeId, "Instance", true, DateTimeOffset.UtcNow));
        if (installed)
            db.PluginInstallations.Add(new PluginInstallation(
                Guid.NewGuid(), TypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    private async Task<(PluginInstanceManager Manager, WeakReference Assembly)> StartedPluginAsync(
        ILogger<PluginInstanceManager>? logger = null)
    {
        Assert.SkipUnless(File.Exists(FixtureDll(Fixture)), "fixture DLLs not built in this configuration");
        Install("1.0.0", Fixture);
        AddInstanceRow(installed: true);

        var manager = NewManager(logger: logger);
        await manager.StartInstanceAsync(_instanceId, default);
        return (manager, ContextOf(_instanceId));
    }

    private static bool CollectUntilDead(WeakReference context)
    {
        for (var i = 0; i < 20 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static System.Reflection.Assembly HeldAssembly(Guid instanceId) =>
        AssemblyLoadContext.All.Single(c => c.Name == $"Plugin.{TypeId}.{instanceId:N}")
            .Assemblies.Single(a => a.GetName().Name == "PluginWithJsonState");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ContextOf(Guid instanceId) =>
        new(AssemblyLoadContext.All.Single(c => c.Name == $"Plugin.{TypeId}.{instanceId:N}")
            .Assemblies.Single(a => a.GetName().Name == "PluginWithJsonState"));
}
