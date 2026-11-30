using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class SecurityHeadersAndCorsTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public SecurityHeadersAndCorsTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = _defaultUserId;
        _client.Dispose();
    }

    [Fact]
    public async Task GetHealthLive_ReturnsRequiredSecurityHeaders()
    {
        var response = await _client.GetAsync("/health/live");

        response.IsSuccessStatusCode.Should().BeTrue();

        response.Headers.Should().ContainKey("X-Content-Type-Options")
            .WhoseValue.Should().Contain("nosniff");

        response.Headers.Should().ContainKey("X-Frame-Options")
            .WhoseValue.Should().Contain("DENY");

        response.Headers.Should().ContainKey("Referrer-Policy")
            .WhoseValue.Should().Contain("strict-origin-when-cross-origin");

        response.Headers.Should().ContainKey("Content-Security-Policy");

        response.Headers.Should().ContainKey("Permissions-Policy")
            .WhoseValue.Should().ContainSingle(x => x.Contains("geolocation=(self)") && x.Contains("microphone=()") && x.Contains("camera=()"));
    }

    [Fact]
    public async Task GetHealthLive_InDevelopment_OmitsHSTS()
    {
        var response = await _client.GetAsync("/health/live");

        response.Headers.Should().NotContainKey("Strict-Transport-Security");
    }

    [Fact]
    public async Task GetHealthReady_ReturnsRequiredSecurityHeaders()
    {
        var response = await _client.GetAsync("/health/ready");

        response.IsSuccessStatusCode.Should().BeTrue();

        response.Headers.Should().ContainKey("X-Content-Type-Options")
            .WhoseValue.Should().Contain("nosniff");

        response.Headers.Should().ContainKey("X-Frame-Options")
            .WhoseValue.Should().Contain("DENY");
    }

    [Fact]
    public async Task RequestWithDisallowedOrigin_NoCorsHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("Origin", "https://evil-domain.example");

        var response = await _client.SendAsync(request);

        response.Headers.Should().NotContainKey("Access-Control-Allow-Origin");
    }

    [Fact]
    public async Task RequestWithAllowedOrigin_ReturnsCorsHeader()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("Origin", "http://localhost:5173");

        var response = await _client.SendAsync(request);

        response.IsSuccessStatusCode.Should().BeTrue();

        response.Headers.Should().ContainKey("Access-Control-Allow-Origin")
            .WhoseValue.Should().Contain("http://localhost:5173");
    }

    [Fact]
    public async Task CorsPreflightRequest_ReturnsProperCorsHeaders()
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/auth/login");
        request.Headers.Add("Origin", "http://localhost:5173");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "Content-Type");

        var response = await _client.SendAsync(request);

        response.IsSuccessStatusCode.Should().BeTrue();

        response.Headers.Should().ContainKey("Access-Control-Allow-Origin")
            .WhoseValue.Should().Contain("http://localhost:5173");

        response.Headers.Should().ContainKey("Access-Control-Allow-Methods");

        response.Headers.Should().ContainKey("Access-Control-Allow-Headers");

        response.Headers.Should().ContainKey("Access-Control-Allow-Credentials");
    }

    [Fact]
    public async Task A_preflight_for_an_uninstall_that_prefers_its_representation_is_allowed()
    {
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/plugins/types/acme-agent");
        request.Headers.Add("Origin", "http://localhost:5173");
        request.Headers.Add("Access-Control-Request-Method", "DELETE");
        request.Headers.Add("Access-Control-Request-Headers", "content-type, prefer");

        var response = await _client.SendAsync(request);

        response.Headers.Should().ContainKey("Access-Control-Allow-Headers")
            .WhoseValue.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries))
            .Should().Contain(header => string.Equals(header, "prefer", StringComparison.OrdinalIgnoreCase),
                "the web client sends Prefer on every uninstall, and a browser refuses the DELETE unless the preflight allows it");
    }

    [Fact]
    public async Task A_cross_origin_client_can_read_which_execution_filters_were_applied()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.Add("Origin", "http://localhost:5173");

        var response = await _client.SendAsync(request);

        response.Headers.Should().ContainKey("Access-Control-Expose-Headers")
            .WhoseValue.SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries))
            .Should().Contain(header => string.Equals(header, "Reeve-Applied-Filters", StringComparison.OrdinalIgnoreCase),
                "the executions page shows a plugin's runs only when the server says it applied the plugin filter");
    }

    [Fact]
    public async Task GetHealthLive_CspHeaderFormat_IsValid()
    {
        var response = await _client.GetAsync("/health/live");

        response.Headers.TryGetValues("Content-Security-Policy", out var cspValues).Should().BeTrue();

        var cspHeader = cspValues!.First();

        cspHeader.Should().Contain("default-src");
        cspHeader.Should().Contain("script-src");
        cspHeader.Should().Contain("frame-ancestors 'none'");
    }

    [Fact]
    public async Task DomainExceptionResponse_StillCarriesSecurityHeaders()
    {
        var adminId = await _factory.CreateUserAsync("sec-headers-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await _client.GetAsync($"/api/baby-monitor/profiles/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.Should().ContainKey("X-Content-Type-Options")
            .WhoseValue.Should().Contain("nosniff");
    }
}
