using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Reeve.Application.Abstractions;

namespace Reeve.Api.E2E.Tests;

public sealed class E2ESurfaceModuleTests
{
    private const string ReleaseAsset = "https://github.com/acme/widget/releases/download/v1.2.3/Widget.dll";

    [Fact]
    public void Setting_the_test_clock_moves_the_clock_the_host_reads()
    {
        using var provider = Compose(E2ESurface.EnvironmentName);
        using var scope = provider.CreateScope();
        var instant = new DateTimeOffset(2031, 3, 4, 5, 6, 7, TimeSpan.Zero);

        scope.ServiceProvider.GetRequiredService<E2ETestClock>().SetNow(instant);

        provider.GetRequiredService<ISystemClock>().UtcNow.Should().Be(instant);
    }

    [Fact]
    public async Task The_github_client_serves_the_stub_binary_for_a_release_asset_before_any_production_handler()
    {
        using var provider = Compose(E2ESurface.EnvironmentName);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("github");

        var response = await client.GetAsync(ReleaseAsset);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(E2EPluginFixture.StubBinary);
    }

    [Fact]
    public async Task Outside_the_E2E_environment_the_github_client_reaches_the_production_handlers()
    {
        using var provider = Compose(Environments.Production);
        var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient("github");

        var send = () => client.GetAsync(ReleaseAsset);

        await send.Should().ThrowAsync<ProductionHandlerReached>();
    }

    private static ServiceProvider Compose(string environment)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<ISystemClock, FixedClock>();
        services.AddTransient<RefusingHandler>();
        services.AddHttpClient("github").AddHttpMessageHandler<RefusingHandler>();
        E2ESurface.AddWhenDeclared(services, new HostingEnvironment { EnvironmentName = environment }, AppContext.BaseDirectory);
        return services.BuildServiceProvider();
    }

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class RefusingHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new ProductionHandlerReached();
    }

    private sealed class ProductionHandlerReached : Exception;
}
