using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Reeve.Domain.Permissions;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class HealthAndProblemDetailsApiTests : IDisposable
{
    private readonly HttpClient client;

    public HealthAndProblemDetailsApiTests(ReeveApiFactory factory)
    {
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.ExcludedPermissions.Clear();
        client.Dispose();
    }

    private async Task<HttpResponseMessage> GetDetailsWithBearerAsync(string token = "test")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/details");
        request.Headers.Authorization = new("Bearer", token);
        return await client.SendAsync(request);
    }

    private static async Task AssertStatusOnlyAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("status").GetString().Should().NotBeNullOrWhiteSpace();
        body.GetProperty("safeMode").ValueKind.Should().BeOneOf(JsonValueKind.True, JsonValueKind.False);
        body.TryGetProperty("safeModeReason", out _).Should().BeFalse();
        body.TryGetProperty("unresolvedSecretReferenceCount", out _).Should().BeFalse();
        body.TryGetProperty("unresolvedSecretReferencesAsOf", out _).Should().BeFalse();
        var checks = body.GetProperty("checks").EnumerateArray().ToList();
        checks.Should().NotBeEmpty();
        foreach (var check in checks)
        {
            check.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
            check.GetProperty("status").GetString().Should().NotBeNullOrWhiteSpace();
            check.TryGetProperty("description", out _).Should().BeFalse();
            check.TryGetProperty("duration", out _).Should().BeFalse();
        }
    }

    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_probe_returns_plain_text_healthy(string path)
    {
        var response = await client.GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/plain");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Be("Healthy");
    }

    [Fact]
    public async Task Health_live_only_includes_self_check()
    {
        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Be("Healthy");
    }

    [Fact]
    public async Task Health_ready_returns_ok_when_all_dependencies_healthy()
    {
        var response = await client.GetAsync("/health/ready");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Health_details_returns_json_with_check_contract()
    {
        var response = await GetDetailsWithBearerAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("status", out var statusProp).Should().BeTrue();
        statusProp.GetString().Should().NotBeNullOrWhiteSpace();

        body.TryGetProperty("duration", out _).Should().BeTrue();
        body.TryGetProperty("oldestKekVersion", out _).Should().BeFalse();
        body.TryGetProperty("unresolvedSecretReferenceCount", out var unresolvedReferenceCount).Should().BeTrue();
        unresolvedReferenceCount.ValueKind.Should().BeOneOf(JsonValueKind.Number, JsonValueKind.Null);

        body.TryGetProperty("checks", out var checksProp).Should().BeTrue();
        checksProp.ValueKind.Should().Be(JsonValueKind.Array);

        var checks = checksProp.EnumerateArray().ToList();
        checks.Should().NotBeEmpty();

        foreach (var check in checks)
        {
            check.TryGetProperty("name", out var nameProp).Should().BeTrue();
            nameProp.GetString().Should().NotBeNullOrWhiteSpace();
            check.TryGetProperty("status", out var checkStatusProp).Should().BeTrue();
            checkStatusProp.GetString().Should().NotBeNullOrWhiteSpace();
            check.TryGetProperty("duration", out _).Should().BeTrue();
        }
    }

    [Fact]
    public async Task Health_details_for_caller_with_no_credential_is_status_only()
    {
        await AssertStatusOnlyAsync(await client.GetAsync("/health/details"));
    }

    [Fact]
    public async Task Health_details_for_caller_with_an_unrecognised_token_is_status_only()
    {
        await AssertStatusOnlyAsync(await GetDetailsWithBearerAsync("pat_invalid"));
    }

    [Fact]
    public async Task Health_details_for_authenticated_caller_without_home_manage_is_status_only()
    {
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        await AssertStatusOnlyAsync(await GetDetailsWithBearerAsync());
    }

    [Fact]
    public async Task Health_details_for_caller_with_home_manage_includes_descriptions()
    {
        var response = await GetDetailsWithBearerAsync();

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("safeModeReason", out _).Should().BeTrue();
        foreach (var check in body.GetProperty("checks").EnumerateArray())
        {
            check.TryGetProperty("description", out _).Should().BeTrue();
        }
    }

    [Fact]
    public async Task Health_details_includes_postgresql_check()
    {
        var response = await client.GetAsync("/health/details");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("checks", out var checksProp).Should().BeTrue();
        var checkNames = checksProp.EnumerateArray()
            .Select(c => c.GetProperty("name").GetString())
            .ToList();

        checkNames.Should().Contain("postgresql");
    }

    [Fact]
    public async Task Health_details_includes_redis_check()
    {
        var response = await client.GetAsync("/health/details");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("checks", out var checksProp).Should().BeTrue();
        var checkNames = checksProp.EnumerateArray()
            .Select(c => c.GetProperty("name").GetString())
            .ToList();

        checkNames.Should().Contain("redis");
    }

    [Fact]
    public async Task Health_details_all_ready_checks_are_healthy_in_integration_environment()
    {
        var response = await client.GetAsync("/health/details");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.TryGetProperty("checks", out var checksProp).Should().BeTrue();
        foreach (var check in checksProp.EnumerateArray())
        {
            check.TryGetProperty("name", out var nameProp).Should().BeTrue();
            check.TryGetProperty("status", out var checkStatus).Should().BeTrue();
            checkStatus.GetString().Should().Be("Healthy",
                because: $"check '{nameProp.GetString()}' should be Healthy in the integration test environment");
        }
    }

    [Fact]
    public async Task Canonical_health_endpoint_returns_traceable_problem_details_404()
    {
        var response = await client.GetAsync("/health");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status404NotFound);
        problem.Title.Should().Be("Not Found");
        problem.Instance.Should().Be("/health");
        problem.Extensions.Should().ContainKey("traceId");
        problem.Extensions["traceId"]?.ToString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Unknown_api_route_returns_traceable_problem_details_404()
    {
        var response = await client.GetAsync("/api/invalid-endpoint");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status404NotFound);
        problem.Title.Should().Be("Not Found");
        problem.Detail.Should().Be("The requested endpoint was not found.");
        problem.Instance.Should().Be("/api/invalid-endpoint");
        problem.Extensions.Should().ContainKey("traceId");
        problem.Extensions["traceId"]?.ToString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Api_version_route_returns_version_json_or_traceable_problem_details()
    {
        var response = await client.GetAsync("/api/version");

        if (response.StatusCode == HttpStatusCode.OK)
        {
            response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            payload.TryGetProperty("version", out var versionNode).Should().BeTrue();
            versionNode.ValueKind.Should().NotBe(JsonValueKind.Null);
            return;
        }

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        problem.Should().NotBeNull();
        problem!.Status.Should().Be(StatusCodes.Status404NotFound);
        problem.Title.Should().Be("Not Found");
        problem.Instance.Should().Be("/api/version");
        problem.Extensions.Should().ContainKey("traceId");
        problem.Extensions["traceId"]?.ToString().Should().NotBeNullOrWhiteSpace();
    }
}
