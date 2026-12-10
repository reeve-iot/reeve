using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.AspNetCore;
using ReeveWorkflow.EntityFrameworkCore;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed partial class WorkflowEnabledApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public WorkflowEnabledApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    private async Task<Guid> CreateWorkflowAsync()
    {
        await factory.SeedHouseholdMemberAsync();
        var created = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Switchable", "x", SeededWorkflow.StartOnly, null, null));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadCreatedWorkflowAsync())!.Id;
    }

    private async Task SetEnabledAsync(Guid workflowId, bool enabled) =>
        (await client.PutAsJsonAsync($"/api/workflows/{workflowId}/enabled", new SetEnabledRequest(enabled)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

    [Fact]
    public async Task The_librarys_execute_endpoint_refuses_a_switched_off_workflow_and_runs_it_again_once_switched_on()
    {
        var workflowId = await CreateWorkflowAsync();
        await SetEnabledAsync(workflowId, false);

        var refused = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the run is refused before it exists");
        (await refused.Content.ReadAsStringAsync()).Should().Contain("workflow-disabled", "the code is Reeve's own");

        await SetEnabledAsync(workflowId, true);

        (await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task No_mounted_library_route_starts_a_run_of_a_switched_off_workflow()
    {
        var workflowId = await CreateWorkflowAsync();
        var routes = MountedLibraryRoutes(workflowId);
        routes.Should().Contain(route => route.Url.EndsWith("/execute", StringComparison.Ordinal),
            "the enumeration must reach the library's own manual-run route");
        await SetEnabledAsync(workflowId, false);

        foreach (var route in routes)
        {
            await CallAsync(route);
            (await RunsOfAsync(workflowId)).Should().Be(0, $"{route.Method} {route.Url} started a switched-off workflow");
        }

        await SetEnabledAsync(workflowId, true);
        foreach (var route in routes)
            await CallAsync(route);
        (await RunsOfAsync(workflowId)).Should().BePositive();
    }

    private sealed record LibraryRoute(string Method, string Url);

    private List<LibraryRoute> MountedLibraryRoutes(Guid workflowId) =>
    [
        .. factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.Metadata.GetMetadata<MethodInfo>()?.DeclaringType?.Assembly
                == typeof(WorkflowApiEndpoints).Assembly)
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                .Select(method => new LibraryRoute(method, Fill(endpoint.RoutePattern.RawText ?? string.Empty, workflowId)))),
    ];

    private static string Fill(string template, Guid workflowId) =>
        '/' + RouteParameter().Replace(template.TrimStart('/'), match =>
            match.Groups["name"].Value == "id" ? workflowId.ToString()
            : match.Groups["constraint"].Value.StartsWith("int", StringComparison.Ordinal) ? "1"
            : Guid.NewGuid().ToString());

    private async Task CallAsync(LibraryRoute route)
    {
        using var request = new HttpRequestMessage(new HttpMethod(route.Method), route.Url);
        if (route.Method is not "GET" and not "DELETE")
            request.Content = JsonContent.Create(new { });
        using var _ = await client.SendAsync(request);
    }

    private async Task<int> RunsOfAsync(Guid workflowId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs
            .CountAsync(log => log.WorkflowId == workflowId);
    }

    [Fact]
    public async Task Reeve_serves_the_state_it_stored_and_answers_each_switch_with_it()
    {
        var workflowId = await CreateWorkflowAsync();
        var created = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Left on", "x", SeededWorkflow.StartOnly, null, null));
        var other = (await created.Content.ReadCreatedWorkflowAsync())!.Id;

        var off = await client.PutAsJsonAsync($"/api/workflows/{workflowId}/enabled", new SetEnabledRequest(false));
        var states = await client.GetFromJsonAsync<WorkflowEnabledStatesResponse>("/api/workflows/enabled");

        (await off.Content.ReadFromJsonAsync<WorkflowEnabledResponse>())
            .Should().BeEquivalentTo(new WorkflowEnabledResponse(workflowId, false));
        states!.DisabledWorkflowIds.Should().Equal([workflowId], "the other workflow has no row and so is enabled");
        states.DisabledWorkflowIds.Should().NotContain(other);
    }

    [Fact]
    public async Task Switching_an_unknown_workflow_answers_not_found()
    {
        await factory.SeedHouseholdMemberAsync();

        var response = await client.PutAsJsonAsync($"/api/workflows/{Guid.NewGuid()}/enabled", new SetEnabledRequest(false));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [GeneratedRegex(@"\{(?<name>\w+)(?::(?<constraint>[^}]+))?\}")]
    private static partial Regex RouteParameter();
}
