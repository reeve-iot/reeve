using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Automations;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Routes;

public sealed class PluginInstanceManagerRoutesTests : PluginInstanceManagerExitTestCore, IAsyncLifetime
{
    private readonly string _databaseName = "pim_routes_" + Guid.NewGuid().ToString("N");
    private readonly RoutedFactory _factory = new();
    private PluginRouteHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await PluginRouteHost.StartAsync();
        using var db = new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(_databaseName).Options);
        db.PluginInstances.Add(new PluginInstance(_instanceId, TypeId, "Instance", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
    }

    // xUnit v3 calls only DisposeAsync when a class has both, so the base cleanup in Dispose runs from here.
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_host is not null)
            {
                await _host.DisposeAsync();
            }
        }
        finally
        {
            Dispose();
        }
    }

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(_databaseName));
        services.AddScoped(_ => _audit);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddScoped<PluginSensitiveConfigMigrator>();
        services.AddScoped(provider => IntegrationSettingsStoreTestFactory.Create(
            provider.GetRequiredService<ReeveDbContext>(), new EphemeralDataProtectionProvider(),
            NullLogger<IntegrationSettingsStore>.Instance));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    protected override DomainMetrics CreateMetrics() => TestDomainMetrics.Create();

    protected override Reeve.Infrastructure.Plugins.Routes.PluginInstanceRoutes CreateInstanceRoutes() => _host.Routes;

    private string Path(string relative) => PluginRouteHost.Path(_instanceId, relative);

    [Fact]
    public async Task A_started_instance_serves_its_routes_and_a_stopped_one_answers_unavailable()
    {
        _factory.Map = (routes, generation) => routes.Get("who", $"generation {generation}");
        var manager = NewManager(registryFactory: _factory);

        await manager.StartInstanceAsync(_instanceId, default);
        (await _host.Client.GetStringAsync(Path("who"))).Should().Be("generation 1");

        await manager.StopInstanceAsync(_instanceId, default);
        (await _host.Client.GetAsync(Path("who"))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        await manager.StartInstanceAsync(_instanceId, default);
        (await _host.Client.GetStringAsync(Path("who"))).Should().Be("generation 2");
    }

    [Fact]
    public async Task A_reload_dispatches_to_the_new_instance_and_answers_not_found_on_a_route_it_dropped()
    {
        _factory.Map = (routes, generation) =>
        {
            routes.Get("who", $"generation {generation}");
            if (generation == 1)
                routes.Get("plain", "plain");
        };
        var manager = NewManager(registryFactory: _factory);
        await manager.StartInstanceAsync(_instanceId, default);
        (await _host.Client.GetStringAsync(Path("plain"))).Should().Be("plain");

        await manager.ReloadPluginInstanceAsync(_instanceId, default);

        (await _host.Client.GetStringAsync(Path("who"))).Should().Be("generation 2");
        (await _host.Client.GetAsync(Path("plain"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_forgotten_instance_answers_not_found_on_its_routes()
    {
        _factory.Map = (routes, _) => routes.Get("who", "here");
        var manager = NewManager(registryFactory: _factory);
        await manager.StartInstanceAsync(_instanceId, default);
        await manager.StopInstanceAsync(_instanceId, default);

        await manager.ForgetInstanceAsync(_instanceId, default);

        (await _host.Client.GetAsync(Path("who"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_instance_whose_routes_are_refused_keeps_running_without_routes()
    {
        _factory.Map = (routes, _) =>
        {
            routes.Get("who", "here");
            throw new InvalidOperationException("the plugin failed while mapping");
        };
        var manager = NewManager(registryFactory: _factory);

        await manager.StartInstanceAsync(_instanceId, default);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        (await _host.Client.GetAsync(Path("who"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");
    }

    [Fact]
    public async Task An_instance_whose_route_the_matcher_could_not_build_keeps_running_and_stops_cleanly()
    {
        _factory.Map = (routes, _) => routes.Get("who/{id:nosuchconstraint}", "here");
        var manager = NewManager(registryFactory: _factory);

        await manager.StartInstanceAsync(_instanceId, default);

        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        (await _host.Client.GetAsync(Path("who/1"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _host.Client.GetStringAsync(PluginRouteHost.HostRoute)).Should().Be("host");
        await manager.StopInstanceAsync(_instanceId, default);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        (await _host.Client.GetAsync(Path("who"))).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_start_a_stop_supersedes_after_its_routes_were_captured_publishes_none_of_them()
    {
        using var mapping = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _factory.Map = (routes, generation) =>
        {
            routes.Get("who", $"generation {generation}");
            mapping.Set();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        var manager = NewManager(registryFactory: _factory);

        var start = Task.Run(() => manager.StartInstanceAsync(_instanceId, default));
        mapping.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        var stop = manager.StopInstanceAsync(_instanceId, default);
        release.Set();
        await start;
        await stop;

        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        (await _host.Client.GetAsync(Path("who"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private sealed class RoutedFactory : IPluginFactory
    {
        private int _generation;

        public Action<IPluginRouteBuilder, int> Map { get; set; } = (_, _) => { };

        public string PluginTypeId => TypeId;
        public string DisplayName => "Routed";
        public string Description => "Maps routes that name the instance generation that serves them.";
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices) =>
            new RoutedPlugin(Map, Interlocked.Increment(ref _generation));
    }

    private sealed class RoutedPlugin(Action<IPluginRouteBuilder, int> map, int generation) : StubPlugin, IPluginRoutes
    {
        public void MapRoutes(IPluginRouteBuilder routes) => map(routes, generation);
    }
}
