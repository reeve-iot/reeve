using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;
using ReeveWorkflow.Core.Model;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WaitBlockCancellationTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;
    private readonly string _defaultUserName = TestAuthHandler.UserName;

    public WaitBlockCancellationTests(ReeveApiFactory factory)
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

    [Fact]
    public async Task Cancelling_a_run_parked_on_a_trigger_ends_it_and_a_later_fire_does_not_wake_it()
    {
        await _factory.SeedHouseholdMemberAsync();
        var triggerId = await WaitableTriggerSeed.CreateAsync(_client);
        var workflowId = await ParkAsync("WaitForTrigger", new { TriggerIds = triggerId, TimeoutSeconds = 60 });

        var cancelled = await CancelParkedAsync(workflowId, "Trigger");
        await WaitableTriggerSeed.FireAsync(_factory.Services, triggerId);

        (await MachineRunProbe.RunsOfAsync(_factory.Services, workflowId)).Should().ContainSingle()
            .Which.Outcome.Should().Be("Cancelled");
        (await MachineRunProbe.HistoryAsync(_factory.Services, cancelled)).Status
            .Should().Be(WorkflowExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task Cancelling_a_run_parked_on_a_template_ends_it()
    {
        await _factory.SeedHouseholdMemberAsync();
        var workflowId = await ParkAsync("WaitTemplate", new { Expression = "expr:1 == 2", TimeoutSeconds = 120 });

        var cancelled = await CancelParkedAsync(workflowId, "Recheck");

        (await MachineRunProbe.HistoryAsync(_factory.Services, cancelled)).Status
            .Should().Be(WorkflowExecutionStatus.Cancelled);
    }

    private async Task<Guid> CancelParkedAsync(Guid workflowId, string parkedKind)
    {
        var parked = await MachineRunProbe.ParkedAsync(_factory.Services, workflowId);
        parked.ParkedKind.Should().Be(parkedKind);

        var response = await _client.PostAsync($"api/workflows/executions/{parked.ExecutionId}/cancel", null);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await MachineRunProbe.FinishedAsync(_factory.Services, workflowId)).Outcome.Should().Be("Cancelled");
        return parked.ExecutionId;
    }

    private async Task<Guid> ParkAsync(string blockTypeId, object configuration)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "wait1", blockTypeId, configuration }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "wait1", mappings = Array.Empty<object>() }
            }
        });

        var createResp = await _client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Cancellation Test WF", null, SeededWorkflow.WellFormed(definition), null, null));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await createResp.Content.ReadCreatedWorkflowAsync();

        var execResp = await _client.PostAsJsonAsync($"api/workflows/{wf!.Id}/execute", new { });
        execResp.StatusCode.Should().Be(HttpStatusCode.OK);
        return wf.Id;
    }
}
