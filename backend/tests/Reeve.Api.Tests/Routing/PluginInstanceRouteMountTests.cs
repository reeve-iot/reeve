using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Api.Routing;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Routes;
using Reeve.PluginAbstractions;

namespace Reeve.Api.Tests.Routing;

public sealed class PluginInstanceRouteMountTests
{
    private const string WasmType = "wasm-type";
    private const string WasmPath = "/api/plugins/" + WasmType + "/anything";
    private const string WasmRoute = "api/plugins/{pluginTypeId}/{**rest}";
    private const string HostListedRoute = "api/host-listed";

    private readonly Guid _instanceId = Guid.NewGuid();

    [Fact]
    public async Task The_instance_dispatched_route_still_answers_next_to_an_instances_own_routes()
    {
        await using var host = await StartAsync();

        var set = host.Publish(_instanceId, routes => routes.Map("own", ["GET"], Instance));

        set.Refusal.Should().BeNull();
        (await host.Client.GetStringAsync($"/api/plugin/{_instanceId:D}/own")).Should().Contain($"api/plugin/{_instanceId:D}/own");
        (await host.Client.GetStringAsync(WasmPath)).Should().Contain(WasmRoute);
    }

    [Fact]
    public async Task An_instance_cannot_shadow_the_instance_dispatched_route()
    {
        await using var host = await StartAsync();

        var rooted = host.Publish(_instanceId, routes =>
        {
            routes.Map("own", ["GET"], Instance);
            routes.Map(WasmPath, ["GET"], Instance);
        });
        var relative = host.Publish(Guid.NewGuid(), routes => routes.Map(WasmPath.TrimStart('/'), ["GET"], Instance));

        rooted.Refusal.Should().NotBeNull();
        relative.Refusal.Should().BeNull();
        (await host.Client.GetStringAsync(WasmPath)).Should().Contain(WasmRoute);
    }

    [Fact]
    public async Task An_instances_routes_stay_out_of_the_host_api_description()
    {
        await using var host = await StartAsync();

        host.Publish(_instanceId, routes => routes.Map("own", ["GET"], Instance)).Refusal.Should().BeNull();

        var described = host.Described();
        described.Should().Contain(HostListedRoute);
        described.Should().NotContain(path => path.StartsWith("api/plugin/", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<Host> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.Services.AddSingleton(Substitute.For<IPluginInstanceManager>());
        builder.Services.AddSingleton<IPluginRouteConvention, AcknowledgedPluginRouteConvention>();
        builder.Services.AddSingleton<PluginInstanceRoutes>();
        builder.Services.AddEndpointsApiExplorer();
        var app = builder.Build();
        app.UseRouting();
        app.Use((HttpContext context, RequestDelegate _) => context.Response.WriteAsync(context.GetEndpoint()?.DisplayName ?? "no endpoint"));
        app.MapGet(HostListedRoute, () => "host");
        app.MapPluginInstanceRoutes();
        app.MapWasmEndpointPlugins();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Host(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public PluginRouteSet Publish(Guid instanceId, Action<IPluginRouteBuilder> map)
        {
            var routes = app.Services.GetRequiredService<PluginInstanceRoutes>();
            var set = routes.Capture(instanceId, new RoutesPlugin(map));
            routes.Publish(instanceId, set);
            return set;
        }

        public IReadOnlyList<string> Described() =>
            app.Services.GetRequiredService<Microsoft.AspNetCore.Mvc.ApiExplorer.IApiDescriptionGroupCollectionProvider>()
                .ApiDescriptionGroups.Items.SelectMany(group => group.Items).Select(item => item.RelativePath ?? "").ToArray();

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    private static Task Instance(HttpContext context) => context.Response.WriteAsync("instance");

    private sealed class RoutesPlugin(Action<IPluginRouteBuilder> map) : IPluginRoutes
    {
        public void MapRoutes(IPluginRouteBuilder routes) => map(routes);
    }
}
