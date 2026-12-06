using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowExecuteNodeFailureHttpStatusTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowExecuteNodeFailureHttpStatusTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
    }

    private async Task<Guid> CreateWorkflowAsync(string name, string definitionJson)
    {
        await factory.SeedHouseholdMemberAsync();
        var workflow = new CreateWorkflowRequest(
            name,
            name,
            SeededWorkflow.WellFormed(definitionJson),
            null,
            null,
            Mode: "Parallel",
            MaxConcurrentRuns: 5,
            MaxQueuedRuns: 0,
            OverflowBehavior: "Drop");
        var response = await client.PostAsJsonAsync("/api/workflows", workflow);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadCreatedWorkflowAsync();
        return created!.Id;
    }

    private async Task<WorkflowExecutionResponse> SingleExecutionAsync(Guid workflowId)
    {
        var response = await client.GetAsync($"/api/workflows/{workflowId}/executions");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var paged = await response.Content.ReadFromJsonAsync<PagedWorkflowExecutionsResponse>();
        paged!.Items.Should().HaveCount(1, because: "exactly one execution attempt was made");
        return paged.Items.Single();
    }

    [Fact]
    public async Task SetRawDeviceProperty_unknown_device_returns_200_with_failed_execution()
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new
                {
                    id = "in1",
                    blockTypeId = "WorkflowInput",
                    configuration = new { }
                },
                new
                {
                    id = "set",
                    blockTypeId = "SetRawDeviceProperty",
                    configuration = new
                    {
                        DeviceId = "00000000-0000-0000-0000-000000000099",
                        PropertyKey = "state",
                        Value = "true"
                    }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "set", mappings = Array.Empty<object>() }
            }
        });
        var workflowId = await CreateWorkflowAsync("unknown-device", definition);

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "a node failing on an unknown device is an internal failure recorded on the execution row, not a transport-level 500");

        var execution = await SingleExecutionAsync(workflowId);
        execution.Status.Should().Be("Failed");
        execution.ErrorMessage.Should().Contain("00000000-0000-0000-0000-000000000099");
    }

    [Fact]
    public async Task WaitForDuration_negative_duration_returns_200_with_failed_execution()
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new
                {
                    id = "in1",
                    blockTypeId = "WorkflowInput",
                    configuration = new { }
                },
                new
                {
                    id = "wait",
                    blockTypeId = "WaitForDuration",
                    configuration = new { DurationMs = -1 }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "wait", mappings = Array.Empty<object>() }
            }
        });
        var workflowId = await CreateWorkflowAsync("negative-duration", definition);

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            because: "an invalid duration is a node-level failure recorded on the execution row, not a transport-level 500");

        var execution = await SingleExecutionAsync(workflowId);
        execution.Status.Should().Be("Failed");
    }
}
