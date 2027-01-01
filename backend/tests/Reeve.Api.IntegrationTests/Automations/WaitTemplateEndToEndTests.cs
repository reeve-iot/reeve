using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;

using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WaitTemplateEndToEndTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;
    private readonly string _defaultUserName = TestAuthHandler.UserName;

    public WaitTemplateEndToEndTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = _defaultUserId;
        TestAuthHandler.UserName = _defaultUserName;
        _factory.Clock.Reset();
    }

    private async Task<Guid> CreateWaitTemplateWorkflowAsync(string expression, int timeoutSeconds = 30, int? pollOverride = null)
    {
        await _factory.SeedHouseholdMemberAsync();

        var config = new Dictionary<string, object>
        {
            ["Expression"] = expression,
            ["TimeoutSeconds"] = timeoutSeconds
        };
        if (pollOverride.HasValue)
            config["PollIntervalSecondsOverride"] = pollOverride.Value;

        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new
                {
                    id = "in1",
                    blockTypeId = "WorkflowInput",
                    configuration = new { },
                    position = new { x = 0, y = 100 }
                },
                new
                {
                    id = "wait1",
                    blockTypeId = "WaitTemplate",
                    configuration = config,
                    position = new { x = 100, y = 100 }
                },
                new
                {
                    id = "out1",
                    blockTypeId = "WorkflowOutput",
                    configuration = new { },
                    position = new { x = 400, y = 100 }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "wait1", mappings = Array.Empty<object>() },
                new { id = "c1", sourceNodeId = "wait1", targetNodeId = "out1",
                    mappings = new[] { new { sourceOutput = "Outcome", targetInput = "result" } } }
            }

        });

        var response = await _client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("WaitTemplate E2E", null, SeededWorkflow.WellFormed(definition), null, """[{"name":"result","type":"String"}]"""));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await response.Content.ReadCreatedWorkflowAsync();
        return wf!.Id;
    }

    private async Task<(Guid WorkflowId, Guid ExecutionId)> CreateAndParkWaitTemplateAsync(
        string expression,
        int timeoutSeconds = 30,
        int? pollOverride = null)
    {
        var workflowId = await CreateWaitTemplateWorkflowAsync(expression, timeoutSeconds, pollOverride);

        var executeResponse = await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "a parked run answers 200 OK with empty output");

        var parked = await MachineRunProbe.ParkedAsync(_factory.Services, workflowId);
        parked.ParkedKind.Should().Be("Recheck");
        return (workflowId, parked.ExecutionId);
    }

    private async Task ExpectSucceededAsync(Guid workflowId, Guid executionId, string waitOutcome)
    {
        (await MachineRunProbe.FinishedAsync(_factory.Services, workflowId)).Outcome.Should().Be("Completed");
        var history = await MachineRunProbe.HistoryAsync(_factory.Services, executionId);
        history.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        history.OutputsJson.Should().Contain(waitOutcome);
    }

    [Fact]
    public async Task A_stored_poll_interval_override_is_ignored_and_the_clock_expression_resumes()
    {
        var reached = _factory.Clock.UtcNow.ToUnixTimeSeconds() + 60;
        var (workflowId, executionId) = await CreateAndParkWaitTemplateAsync(
            expression: $"expr:${{now.epoch}} >= {reached}",
            timeoutSeconds: 300,
            pollOverride: 3);

        _factory.Clock.UtcNow += TimeSpan.FromSeconds(90);

        await ExpectSucceededAsync(workflowId, executionId, "satisfied");
    }

    [Fact]
    public async Task An_exported_workflow_with_a_stored_poll_interval_override_validates_imports_and_runs()
    {
        var source = await CreateWaitTemplateWorkflowAsync("expr:1 == 2", timeoutSeconds: 2, pollOverride: 3);
        var export = await _client.GetStringAsync($"api/workflows/{source}/export");
        export.Should().Contain("PollIntervalSecondsOverride");

        var validated = await _client.PostAsync("api/workflows/import/validate",
            new StringContent(export, System.Text.Encoding.UTF8, "application/json"));
        validated.StatusCode.Should().Be(HttpStatusCode.OK);
        var imported = await _client.PostAsync("api/workflows/import",
            new StringContent($$"""{"definition":{{export}}}""", System.Text.Encoding.UTF8, "application/json"));
        imported.IsSuccessStatusCode.Should().BeTrue(await imported.Content.ReadAsStringAsync());

        var workflows = await _client.GetFromJsonAsync<JsonElement>("api/workflows");
        var copy = workflows.EnumerateArray().Select(workflow => workflow.GetProperty("id").GetGuid()).Single(id => id != source);
        var executed = await _client.PostAsJsonAsync($"api/workflows/{copy}/execute", new { });
        executed.StatusCode.Should().Be(HttpStatusCode.OK, await executed.Content.ReadAsStringAsync());
        var parked = await MachineRunProbe.ParkedAsync(_factory.Services, copy);
        _factory.Clock.UtcNow += TimeSpan.FromSeconds(6);

        await ExpectSucceededAsync(copy, parked.ExecutionId, "timed_out");
    }

    [Fact]
    public async Task WaitTemplate_resumes_with_timed_out_when_no_satisfying_event()
    {
        var (workflowId, executionId) = await CreateAndParkWaitTemplateAsync(
            expression: "expr:1 == 2",
            timeoutSeconds: 2);

        _factory.Clock.UtcNow += TimeSpan.FromSeconds(6);

        await ExpectSucceededAsync(workflowId, executionId, "timed_out");
    }
}
