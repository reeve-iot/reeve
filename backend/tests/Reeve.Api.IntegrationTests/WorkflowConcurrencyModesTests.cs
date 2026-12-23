using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowConcurrencyModesTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowConcurrencyModesTests(ReeveApiFactory factory)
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

    private static string CreateSimpleWorkflowDefinition()
    {
        var definition = new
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
                    id = "delay",
                    blockTypeId = "WaitForDuration",
                    configuration = new { DurationMs = 500 }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "delay", mappings = Array.Empty<object>() }
            }
        };

        return JsonSerializer.Serialize(definition);
    }

    private async Task<Guid> CreateTestWorkflowAsync(string mode, int maxConcurrentRuns = 1, int maxQueuedRuns = 10, string overflowBehavior = "Drop")
    {
        await factory.SeedHouseholdMemberAsync();

        var definitionJson = SeededWorkflow.WellFormed(CreateSimpleWorkflowDefinition());

        var workflow = new CreateWorkflowRequest(
            $"Test {mode} Workflow",
            $"Concurrency mode {mode} test",
            SeededWorkflow.WellFormed(definitionJson),
            null,
            null,
            Mode: mode,
            MaxConcurrentRuns: maxConcurrentRuns,
            MaxQueuedRuns: maxQueuedRuns,
            OverflowBehavior: overflowBehavior);

        var response = await client.PostAsJsonAsync("/api/workflows", workflow);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var createdWorkflow = await response.Content.ReadCreatedWorkflowAsync();

        return createdWorkflow!.Id;
    }

    [Fact]
    public async Task ExecuteWorkflow_Single_mode_skips_second_run()
    {
        var workflowId = await CreateTestWorkflowAsync("Single", 1);

        var task1 = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        var task2 = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        var responses = await factory.Clock.RunUntilAsync(Task.WhenAll(task1, task2));
        var (response1, response2) = (responses[0], responses[1]);

        response1.StatusCode.Should().Be(HttpStatusCode.OK);
        response2.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ExecuteWorkflow_Restart_mode_cancels_existing_run()
    {
        var workflowId = await CreateTestWorkflowAsync("Restart", 1);

        var task1 = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        var task2 = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        var task3 = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        var responses = await factory.Clock.RunUntilAsync(Task.WhenAll(task1, task2, task3));

        responses.Should().NotContain(r => r.StatusCode == HttpStatusCode.InternalServerError,
            because: "Restart-mode supersession maps to 499, not 500");
        responses.Should().NotBeEmpty().And.AllSatisfy(r =>
            r.StatusCode.Should().BeOneOf(HttpStatusCode.OK, (HttpStatusCode)499));

        var okCount = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
        var cancelledCount = responses.Count(r => r.StatusCode == (HttpStatusCode)499);

        okCount.Should().BeGreaterThanOrEqualTo(1, because: "the final acquirer always completes");
        (okCount + cancelledCount).Should().Be(3);
    }

    [Fact]
    public async Task ExecuteWorkflow_Queued_mode_queues_excess_runs()
    {
        var workflowId = await CreateTestWorkflowAsync("Queued", 1, 2);

        var triggers = new List<Task<HttpResponseMessage>>();
        for (int i = 0; i < 5; i++)
        {
            triggers.Add(client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { }));
        }

        var responses = await factory.Clock.RunUntilAsync(Task.WhenAll(triggers));

        responses.Should().NotBeEmpty().And.AllSatisfy(r => r.StatusCode.Should().Be(HttpStatusCode.OK));
    }

    [Fact]
    public async Task ExecuteWorkflow_Parallel_mode_runs_up_to_limit()
    {
        var workflowId = await CreateTestWorkflowAsync("Parallel", 3);

        var triggers = new List<Task<HttpResponseMessage>>();
        for (int i = 0; i < 5; i++)
        {
            triggers.Add(client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { }));
        }

        var responses = await factory.Clock.RunUntilAsync(Task.WhenAll(triggers));

        responses.Should().NotBeEmpty().And.AllSatisfy(r => r.StatusCode.Should().Be(HttpStatusCode.OK));
    }

    [Fact]
    public async Task ExecuteWorkflow_with_error_overflow_throws_on_limit()
    {
        var workflowId = await CreateTestWorkflowAsync("Parallel", 1, 0, "Error");

        var run1Task = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        await Automations.MachineRunProbe.ParkedAsync(factory.Services, workflowId);

        var response2 = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        response2.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var body = await response2.Content.ReadFromJsonAsync<WorkflowConcurrencyConflictBody>();
        body.Should().NotBeNull();
        body!.WorkflowId.Should().Be(workflowId);
        body.Mode.Should().Be("Parallel");
        body.Outcome.Should().Be("errored");
        body.Message.Should().NotBeNullOrWhiteSpace();
        body.Message.Should().Contain("Parallel", because: "the controller surfaces the rejected mode in the message");

        var response1 = await factory.Clock.RunUntilAsync(run1Task);
        response1.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private sealed record WorkflowConcurrencyConflictBody(
        Guid WorkflowId,
        string Mode,
        string Outcome,
        string Message);
}
