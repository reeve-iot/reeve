using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Api.Authentication;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed partial class DeviceFilteredTokenAuthoringApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient session;

    public DeviceFilteredTokenAuthoringApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        session = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        factory.SeedHouseholdMemberAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    private sealed record Call(string Method, string Url)
    {
        public bool SeedsTheDemoHome => Url.EndsWith("/demo-content", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_authoring_route_refuses_a_device_filtered_token_and_not_an_unfiltered_one()
    {
        var (filtered, unfiltered) = await TokensAsync();
        var calls = MarkedCalls();
        calls.Select(call => call.Url).Should()
            .Contain(url => url.EndsWith("/bundle/import", StringComparison.Ordinal))
            .And.Contain(url => url.EndsWith("/debug-sessions", StringComparison.Ordinal))
            .And.Contain(url => url.EndsWith("/install-with-inputs", StringComparison.Ordinal))
            .And.Contain(url => url.EndsWith("/preview-expression", StringComparison.Ordinal))
            .And.Contain(url => url.EndsWith("/demo-content", StringComparison.Ordinal));

        foreach (var call in calls)
        {
            using var refused = await SendAsync(filtered, call);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{call.Method} {call.Url} authors");
            (await refused.Content.ReadAsStringAsync()).Should().Contain(DeviceFilteredTokenAuthoring.Sentence,
                $"{call.Method} {call.Url} says why");

            if (call.SeedsTheDemoHome)
                continue;

            using var admitted = await SendAsync(unfiltered, call);
            (await admitted.Content.ReadAsStringAsync()).Should().NotContain(DeviceFilteredTokenAuthoring.Sentence,
                $"{call.Method} {call.Url} is open to a token without a device filter");
        }
    }

    [Theory]
    [InlineData("/hubs/workflow-debug", true)]
    [InlineData("/hubs/workflows", false)]
    public async Task A_device_filtered_token_cannot_connect_to_the_debugger_only(string hub, bool refused)
    {
        var (filtered, unfiltered) = await TokensAsync();

        var narrow = await filtered.PostAsync($"{hub}/negotiate?negotiateVersion=1", null);
        var full = await unfiltered.PostAsync($"{hub}/negotiate?negotiateVersion=1", null);

        narrow.StatusCode.Should().Be(refused ? HttpStatusCode.Forbidden : HttpStatusCode.OK);
        full.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_device_filtered_token_still_runs_reads_operates_switches_off_and_removes()
    {
        var (filtered, _) = await TokensAsync();
        var created = await session.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Runnable", "x", SeededWorkflow.OneBlock, null, null));
        var workflowId = (await created.Content.ReadCreatedWorkflowAsync())!.Id;
        var automation = await (await session.PostAsJsonAsync("/api/automations",
                new CreateAutomationRequest("Wrapper", null, workflowId, null, [])))
            .Content.ReadFromJsonAsync<AutomationResponse>();

        var trigger = await (await session.PostAsJsonAsync($"/api/automations/{automation!.Id}/triggers",
                new CreateAutomationTriggerRequest("Cron", """{"cronExpression":"0 0 1 1 *"}""")))
            .Content.ReadFromJsonAsync<AutomationTriggerResponse>();
        var flag = await CreateHelperAsync("Boolean", "filtered_flag", "false");
        var counter = await CreateHelperAsync("Counter", "filtered_counter", "0");

        (await filtered.PostAsJsonAsync($"/api/helpers/{flag}/value", new SetHelperValueRequest("true")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.PostAsJsonAsync($"/api/helpers/{counter}/increment", new IncrementHelperRequest(1)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.DeleteAsync($"/api/automations/{automation.Id}/triggers/{trigger!.Id}"))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await filtered.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.GetAsync("/api/helpers")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.PutAsJsonAsync($"/api/automations/{automation.Id}/enabled", new SetEnabledRequest(false)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.PutAsJsonAsync($"/api/automations/{automation.Id}/debug", new SetDebugModeRequest(false)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.DeleteAsync($"/api/automations/{automation.Id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await filtered.PutAsJsonAsync($"/api/workflows/{workflowId}/enabled", new SetEnabledRequest(false)))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_helper_schema_names_devices_only_to_a_token_without_a_device_filter()
    {
        var (filtered, unfiltered) = await TokensAsync();

        var refused = await filtered.GetAsync("/api/expressions/context-schema?scope=helper");

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().Contain(DeviceFilteredTokenAuthoring.Sentence);
        (await unfiltered.GetAsync("/api/expressions/context-schema?scope=helper"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await filtered.GetAsync("/api/expressions/context-schema?scope=global"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<Guid> CreateHelperAsync(string type, string name, string valueJson)
    {
        var created = await session.PostAsJsonAsync("/api/helpers",
            new CreateHelperRequest(type, name, name, valueJson, "{}", null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadFromJsonAsync<HelperDto>())!.Id;
    }

    private async Task<(HttpClient Filtered, HttpClient Unfiltered)> TokensAsync()
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"filtered-author-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var device = await factory.CreateDeviceAsync("0xFILTERED01", "In the token's filter", null, controllable: true);
        var permissions = await session.GetFromJsonAsync<string[]>("/api/users/me/tokens/permissions");

        return (
            await TokenAsync(permissions!, new PatDeviceFilterPayload("devices", GroupIds: null, DeviceIds: [device])),
            await TokenAsync(permissions!, new PatDeviceFilterPayload("all")));
    }

    private async Task<HttpClient> TokenAsync(string[] permissions, PatDeviceFilterPayload devices)
    {
        var created = await session.PostAsJsonAsync("/api/users/me/tokens", new CreatePersonalAccessTokenRequest(
            $"authoring-{Guid.NewGuid():N}", null, Scopes: new PatScopePayload(permissions, devices)));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var token = (await created.Content.ReadFromJsonAsync<CreatePersonalAccessTokenResponse>())!.Token;
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {token}");
        return client;
    }

    private List<Call> MarkedCalls() =>
    [
        .. factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<HubMetadata>() is null
                && (endpoint.Metadata.GetMetadata<RefusesDeviceFilteredTokenAttribute>() is not null
                    || endpoint.Metadata.GetMetadata<RefusesDeviceFilteredTokenSwitchingOnAttribute>() is not null))
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods
                .Select(method => new Call(method,
                    '/' + RouteParameter().Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), Fill)))),
    ];

    private static string Fill(Match parameter) =>
        parameter.Groups["constraint"].Value.StartsWith("int", StringComparison.Ordinal)
            ? "1"
            : Guid.NewGuid().ToString();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Call call)
    {
        using var request = new HttpRequestMessage(new HttpMethod(call.Method), call.Url);
        request.Content = call.Url switch
        {
            var url when url.EndsWith("/bundle/import", StringComparison.Ordinal) =>
                new MultipartFormDataContent { { new ByteArrayContent([0]), "file", "bundle.zip" } },
            var url when url.EndsWith("/enabled", StringComparison.Ordinal) => JsonContent.Create(new SetEnabledRequest(true)),
            var url when url.EndsWith("/debug", StringComparison.Ordinal) => JsonContent.Create(new SetDebugModeRequest(true)),
            _ => JsonContent.Create(new { }),
        };
        return await client.SendAsync(request);
    }

    [GeneratedRegex(@"\{(?<name>[^}:]+)(:(?<constraint>[^}]+))?\}")]
    private static partial Regex RouteParameter();
}
