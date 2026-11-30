using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.Recovery;

[Collection("IntegrationTests")]
public sealed class SafeModeFenceTests : IDisposable
{
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly WebApplicationFactory<Program> safeModeFactory;
    private readonly HttpClient client;

    public SafeModeFenceTests(ReeveApiFactory factory)
    {
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        TestAuthHandler.UserId = factory.CreateUserAsync("safe-mode-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true)
            .GetAwaiter().GetResult();
        safeModeFactory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll(typeof(ISafeModeState));
            services.AddSingleton<ISafeModeState>(new SafeModeState(true, "Fence test."));
        }));
        client = safeModeFactory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        client.Dispose();
        safeModeFactory.Dispose();
    }

    [Fact]
    public async Task Readiness_answers_503_and_liveness_stays_200()
    {
        using var ready = await client.GetAsync("/health/ready");
        using var live = await client.GetAsync("/health/live");

        ready.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        live.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/version")]
    [InlineData("/api/client-config")]
    [InlineData("/api/auth/login-options")]
    [InlineData("/api/auth/me")]
    [InlineData("/api/system/status")]
    [InlineData("/api/admin/recovery/status")]
    [InlineData("/api/admin/recovery/plugins")]
    [InlineData("/api/admin/cluster/status")]
    public async Task The_sign_in_and_cluster_tab_calls_are_served(string route)
    {
        using var response = await client.GetAsync(route);

        response.StatusCode.Should().Be(HttpStatusCode.OK, route);
    }

    [Fact]
    public async Task A_recovery_restart_request_is_not_refused_by_the_fence()
    {
        using var response = await client.PostAsJsonAsync(
            "/api/admin/recovery/restart", new { confirm = true, replicaId = "no-such-replica-4d1e" });

        (await ErrorCodeAsync(response)).Should().NotBe("replica_not_serving");
    }

    [Fact]
    public async Task A_route_outside_the_exempt_set_is_refused_with_replica_not_serving()
    {
        using var response = await client.GetAsync("/api/rooms");

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorCodeAsync(response)).Should().Be("replica_not_serving");
        response.Headers.RetryAfter?.Delta.Should().BeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public async Task A_hub_negotiate_is_refused()
    {
        using var response = await client.PostAsync("/hubs/devices/negotiate?negotiateVersion=1", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorCodeAsync(response)).Should().Be("replica_not_serving");
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }
}
