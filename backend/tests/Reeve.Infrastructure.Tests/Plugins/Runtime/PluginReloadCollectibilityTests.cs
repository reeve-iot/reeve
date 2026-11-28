using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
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
using Reeve.Infrastructure.Tests.Plugins.Routes;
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

    private PluginRouteHost? _routeHost;

    protected override Reeve.Infrastructure.Plugins.Routes.PluginInstanceRoutes CreateInstanceRoutes() =>
        _routeHost?.Routes ?? base.CreateInstanceRoutes();

    [SkippableFact]
    public async Task A_reload_of_an_instance_serving_routes_leaves_the_replaced_plugins_context_collectible()
    {
        await using var host = _routeHost = await PluginRouteHost.StartAsync();
        var (manager, replaced) = await StartedPluginAsync();
        var path = PluginRouteHost.Path(_instanceId, "state");
        (await host.Client.GetStringAsync(path)).Should().Contain("\"count\":1");
        await CallEveryRouteAsync(host);
        var retained = host.Routes.Endpoints.OfType<RouteEndpoint>().ToArray();

        await manager.ReloadPluginInstanceAsync(_instanceId, default);
        await CallEveryRouteAsync(host);

        (await host.Client.GetStringAsync(path)).Should().Contain("\"count\":1", "the reloaded instance serves the route");
        CollectUntilDead(replaced).Should().BeTrue(
            "neither the route source, routing nor an endpoint a host cache kept from before the reload may keep the replaced context");
        var routedBeforeTheReload = new DefaultHttpContext();
        await retained.Single(StateRead).RequestDelegate!(routedBeforeTheReload);
        routedBeforeTheReload.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable,
            "an endpoint matched before the reload no longer runs the replaced instance");
        GC.KeepAlive(manager);
    }

    [SkippableFact]
    public async Task A_stop_of_an_instance_serving_routes_answers_unavailable_and_leaves_its_context_collectible()
    {
        await using var host = _routeHost = await PluginRouteHost.StartAsync();
        var (manager, stopped) = await StartedPluginAsync();
        var path = PluginRouteHost.Path(_instanceId, "state");
        (await host.Client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK);
        await CallEveryRouteAsync(host);

        await manager.StopInstanceAsync(_instanceId, default);

        (await host.Client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        CollectUntilDead(stopped).Should().BeTrue("a stopped instance's routes are host placeholders, not its endpoints");
        GC.KeepAlive(manager);
    }

    [SkippableFact]
    public async Task A_reload_leaves_the_replaced_plugins_context_collectible()
    {
        var (manager, replaced) = await StartedPluginAsync();

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        CollectUntilDead(replaced).Should().BeTrue("nothing the host keeps may reach the context that was replaced");
        GC.KeepAlive(manager);
    }

    [SkippableFact]
    public async Task A_stop_leaves_the_stopped_plugins_context_collectible()
    {
        var (manager, stopped) = await StartedPluginAsync();

        await manager.StopInstanceAsync(_instanceId, default);

        CollectUntilDead(stopped).Should().BeTrue("a plugin that was stopped is not coming back in this context");
        GC.KeepAlive(manager);
    }

    [SkippableFact]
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

    [SkippableFact]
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

    [SkippableFact]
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

    [SkippableFact]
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
        Skip.IfNot(File.Exists(FixtureDll(Fixture)), "fixture DLLs not built in this configuration");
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
        Skip.IfNot(File.Exists(FixtureDll(Fixture)), "fixture DLLs not built in this configuration");
        Install("1.0.0", Fixture);
        AddInstanceRow(installed: true);

        var manager = NewManager(logger: logger);
        await manager.StartInstanceAsync(_instanceId, default);
        return (manager, ContextOf(_instanceId));
    }

    private static bool StateRead(RouteEndpoint endpoint) =>
        endpoint.RoutePattern.PathSegments.Count > 0
        && endpoint.RoutePattern.PathSegments[^1].Parts is [RoutePatternLiteralPart { Content: "state" }]
        && endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET") == true;

    private async Task CallEveryRouteAsync(PluginRouteHost host)
    {
        var posted = await host.Client.PostAsync(PluginRouteHost.Path(_instanceId, "state"),
            new StringContent("{\"name\":\"b\",\"count\":3,\"tags\":[]}", System.Text.Encoding.UTF8, "application/json"));
        (await posted.Content.ReadAsStringAsync()).Should().Be("3");
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "mode/Loud"))).Should().Be("Loud");
        (await host.Client.GetStringAsync(PluginRouteHost.Path(_instanceId, "services"))).Should().Be("missing host",
            "the request services resolve no service closed over the plugin's type, only the logger factory the result helpers need");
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
