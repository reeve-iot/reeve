using System.Net;
using AwesomeAssertions;
using Xunit;

namespace Reeve.PluginHost.Tests;

public sealed class PoolHealthServerTests : IAsyncDisposable
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly PoolReadiness readiness = new();
    private readonly HttpClient http = new();
    private PoolHealthServer? server;

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        if (server is not null)
        {
            await server.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_endpoint_answers_503_until_the_silo_is_active()
    {
        await StartAsync();

        (await GetAsync(PoolHealthServer.Path)).Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task The_endpoint_answers_200_while_the_silo_is_active_and_503_again_when_it_stops()
    {
        await StartAsync();

        using (readiness.SiloActive())
        {
            (await GetAsync(PoolHealthServer.Path)).Should().Be(HttpStatusCode.OK);
        }

        (await GetAsync(PoolHealthServer.Path)).Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_path_other_than_the_health_path_is_not_found_even_while_the_silo_is_active()
    {
        await StartAsync();
        using var active = readiness.SiloActive();

        (await GetAsync("/other")).Should().Be(HttpStatusCode.NotFound);
    }

    private async Task StartAsync() =>
        server = await PoolHealthServer.StartAsync(0, readiness, CancellationToken.None).WaitAsync(HangGuard);

    private async Task<HttpStatusCode> GetAsync(string path)
    {
        using var response = await http.GetAsync(new Uri($"http://127.0.0.1:{server!.Port}{path}")).WaitAsync(HangGuard);
        return response.StatusCode;
    }
}
