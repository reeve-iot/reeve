using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ConfigFlowGoneTests
{
    private readonly ReeveApiFactory factory;

    public ConfigFlowGoneTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> CreateAdminUserAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = id;
        return id;
    }

    [Fact]
    public async Task Submit_after_abort_returns_410_with_CONFIG_FLOW_EXPIRED_error_code()
    {
        await CreateAdminUserAsync("submit-admin");
        var client = factory.CreateClient();

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        var abortResp = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var submitResp = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.Gone);
        submitResp.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");

        var raw = await submitResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var hasErrorCode = doc.RootElement.TryGetProperty("errorCode", out var codeProp);
        hasErrorCode.Should().BeTrue("the 410 ProblemDetails must surface the structured error code");
        codeProp.GetString().Should().Be("CONFIG_FLOW_EXPIRED",
            "the frontend dispatches on the stable code, not the human-readable message");
    }

    [Fact]
    public async Task Abort_after_abort_returns_410_with_CONFIG_FLOW_EXPIRED_error_code()
    {
        await CreateAdminUserAsync("abort-admin");
        var client = factory.CreateClient();

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        var secondAbort = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        secondAbort.StatusCode.Should().Be(HttpStatusCode.Gone);

        var raw = await secondAbort.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        doc.RootElement.TryGetProperty("errorCode", out var codeProp).Should().BeTrue();
        codeProp.GetString().Should().Be("CONFIG_FLOW_EXPIRED");
    }
}
