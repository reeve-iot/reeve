using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Fires;

using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WaitForTriggerEndToEndTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;
    private readonly string _defaultUserName = TestAuthHandler.UserName;

    public WaitForTriggerEndToEndTests(ReeveApiFactory factory)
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

    private string _triggerId = null!;

    private async Task<Guid> CreateWaitForTriggerWorkflowAsync(int timeoutSeconds = 30)
    {
        await _factory.SeedHouseholdMemberAsync();
        _triggerId = await WaitableTriggerSeed.CreateAsync(_client);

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
                    blockTypeId = "WaitForTrigger",
                    configuration = new { TriggerIds = _triggerId, TimeoutSeconds = timeoutSeconds },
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
                    mappings = new[]
                    {
                        new { sourceOutput = "Outcome", targetInput = "result" }
                    } }
            }
        });

        var response = await _client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("WaitForTrigger E2E", null, SeededWorkflow.WellFormed(definition), null, """[{"name":"result","type":"String"}]"""));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await response.Content.ReadCreatedWorkflowAsync();
        return wf!.Id;
    }

    private async Task<MachineRunState> ExecuteAndParkAsync(Guid workflowId)
    {
        var executeResponse = await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "a parked run answers 200 OK with empty output (not 500)");

        var parked = await MachineRunProbe.ParkedAsync(_factory.Services, workflowId);
        parked.ParkedKind.Should().Be("Trigger");
        return parked;
    }

    private async Task ExpectSucceededAsync(Guid workflowId, Guid executionId, string waitOutcome)
    {
        (await MachineRunProbe.FinishedAsync(_factory.Services, workflowId)).Outcome.Should().Be("Completed");
        var history = await MachineRunProbe.HistoryAsync(_factory.Services, executionId);
        history.Status.Should().Be(WorkflowExecutionStatus.Succeeded);
        history.OutputsJson.Should().Contain(waitOutcome);
        (await MachineRunProbe.EngineRowsAsync(_factory.Services, workflowId)).Should().Be(0);
    }

    private async Task FireAsync(IReadOnlyDictionary<string, object?>? payload = null) =>
        (await WaitableTriggerSeed.FireAsync(_factory.Services, _triggerId, payload)).Should().Be(AutomationFireResult.Started);

    [Fact]
    public async Task Smoke_suspend_fire_resume_complete_round_trip()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 60);
        var parked = await ExecuteAndParkAsync(workflowId);

        await FireAsync();

        await ExpectSucceededAsync(workflowId, parked.ExecutionId, "satisfied");
    }

    [Fact]
    public async Task WaitForTrigger_resumes_on_satisfied_branch_with_trigger_data()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 60);
        var parked = await ExecuteAndParkAsync(workflowId);

        await FireAsync(new Dictionary<string, object?> { ["event"] = "device_on" });

        await ExpectSucceededAsync(workflowId, parked.ExecutionId, "satisfied");
    }

    [Fact]
    public async Task WaitForTrigger_resumes_on_timed_out_branch_when_timeout_elapses()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 2);
        var parked = await ExecuteAndParkAsync(workflowId);

        _factory.Clock.UtcNow += TimeSpan.FromSeconds(3);

        await ExpectSucceededAsync(workflowId, parked.ExecutionId, "timed_out");
    }
}
