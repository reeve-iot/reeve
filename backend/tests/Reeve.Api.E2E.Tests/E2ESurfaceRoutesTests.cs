using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Http;

namespace Reeve.Api.E2E.Tests;

public sealed class E2ESurfaceRoutesTests
{
    private static readonly string[] TestRoutes = ["/api/test/reset", "/api/test/clock", "/api/test/clock/reset", "/api/discovery/candidates-seed"];

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("Staging")]
    public async Task Outside_the_E2E_environment_the_test_routes_are_not_mapped_although_the_surface_is_present(string environment)
    {
        await using var host = await StartAsync(environment, AppContext.BaseDirectory);

        foreach (var route in TestRoutes)
        {
            (await host.Client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.NotFound, route);
        }

        (await host.Client.GetAsync("/api/discovery/scan")).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task The_E2E_environment_with_the_surface_present_maps_the_test_routes()
    {
        await using var host = await StartAsync(E2ESurface.EnvironmentName, AppContext.BaseDirectory);

        foreach (var route in TestRoutes)
        {
            (await host.Client.GetAsync(route)).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed, route);
        }
    }

    [Fact]
    public async Task The_E2E_environment_without_the_surface_refuses_to_start()
    {
        var productionImage = Directory.CreateTempSubdirectory();
        try
        {
            var start = () => StartAsync(E2ESurface.EnvironmentName, productionImage.FullName);

            (await start.Should().ThrowAsync<E2ESurfaceMissingException>())
                .Which.ExpectedPath.Should().StartWith(productionImage.FullName);
        }
        finally
        {
            productionImage.Delete(recursive: true);
        }
    }

    private static async Task<Host> StartAsync(string environment, string applicationDirectory)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.ServerUrlsKey, "http://127.0.0.1:0");
        builder.Services.AddReeveControllers()
            .ConfigureApplicationPartManager(parts =>
            {
                parts.ApplicationParts.Clear();
                parts.ApplicationParts.Add(new AssemblyPart(typeof(E2ESurface).Assembly));
            });
        E2ESurface.AddWhenDeclared(builder.Services, builder.Environment, applicationDirectory);
        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Host(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private sealed class Host(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
