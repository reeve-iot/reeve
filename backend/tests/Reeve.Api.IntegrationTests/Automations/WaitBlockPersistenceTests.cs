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
public sealed class WaitBlockPersistenceTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;
    private readonly string _defaultUserName = TestAuthHandler.UserName;

    public WaitBlockPersistenceTests(ReeveApiFactory factory)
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
    public async Task A_parked_run_is_stored_and_completes_when_its_trigger_fires()
    {
        await _factory.SeedHouseholdMemberAsync();
        var triggerId = await WaitableTriggerSeed.CreateAsync(_client);
        var workflowId = await ParkAsync("WaitForTrigger", new { TriggerIds = triggerId, TimeoutSeconds = 60 });
        var parked = await MachineRunProbe.ParkedAsync(_factory.Services, workflowId);

        await WaitableTriggerSeed.FireAsync(_factory.Services, triggerId);

        (await MachineRunProbe.FinishedAsync(_factory.Services, workflowId)).Outcome.Should().Be("Completed");
        (await MachineRunProbe.HistoryAsync(_factory.Services, parked.ExecutionId)).Status
            .Should().Be(WorkflowExecutionStatus.Succeeded);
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
            new CreateWorkflowRequest("Persistence Test WF", null, SeededWorkflow.WellFormed(definition), null, null));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await createResp.Content.ReadCreatedWorkflowAsync();

        var execResp = await _client.PostAsJsonAsync($"api/workflows/{wf!.Id}/execute", new { });
        execResp.StatusCode.Should().Be(HttpStatusCode.OK);
        return wf.Id;
    }
}
