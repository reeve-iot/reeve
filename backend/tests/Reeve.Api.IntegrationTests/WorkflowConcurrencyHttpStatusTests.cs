using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkflowConcurrencyHttpStatusTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowConcurrencyHttpStatusTests(ReeveApiFactory factory)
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

    private static string CreateSimpleWorkflowDefinition(int durationMs = 500)
    {
        var definition = new
        {
            nodes = new object[]
            {
                new
                {
                    id = "start",
                    blockTypeId = "WorkflowInput",
                    configuration = new { }
                },
                new
                {
                    id = "delay",
                    blockTypeId = "WaitForDuration",
                    configuration = new { DurationMs = durationMs }
                }
            },
            edges = new object[]
            {
                new { id = "c_start_delay", sourceNodeId = "start", targetNodeId = "delay", mappings = Array.Empty<object>() }
            }
        };
        return JsonSerializer.Serialize(definition);
    }

    private async Task<Guid> CreateTestWorkflowAsync(string mode, int maxConcurrentRuns = 1, int maxQueuedRuns = 10, string overflowBehavior = "Drop", int durationMs = 500)
    {
        await factory.SeedHouseholdMemberAsync();
        var definitionJson = SeededWorkflow.WellFormed(CreateSimpleWorkflowDefinition(durationMs));
        var workflow = new CreateWorkflowRequest(
            $"{mode} workflow",
            $"mode {mode}",
            SeededWorkflow.WellFormed(definitionJson),
            null,
            null,
            Mode: mode,
            MaxConcurrentRuns: maxConcurrentRuns,
            MaxQueuedRuns: maxQueuedRuns,
            OverflowBehavior: overflowBehavior);
        var response = await client.PostAsJsonAsync("/api/workflows", workflow);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadCreatedWorkflowAsync();
        return created!.Id;
    }

    [Fact]
    public async Task Error_overflow_409_body_has_exact_documented_shape()
    {
        var workflowId = await CreateTestWorkflowAsync(
            mode: "Parallel",
            maxConcurrentRuns: 1,
            maxQueuedRuns: 0,
            overflowBehavior: "Error",
            durationMs: 500);

        var run1Task = client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        await Automations.MachineRunProbe.ParkedAsync(factory.Services, workflowId);

        var response2 = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });
        response2.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var raw = await response2.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        root.ValueKind.Should().Be(JsonValueKind.Object, because: "the spec mandates a JSON object body");

        root.TryGetProperty("workflowId", out var workflowIdProp).Should().BeTrue(
            because: "the 409 body must carry the workflow id so callers can correlate without parsing the URL");
        root.TryGetProperty("mode", out var modeProp).Should().BeTrue();
        root.TryGetProperty("outcome", out var outcomeProp).Should().BeTrue();
        root.TryGetProperty("message", out var messageProp).Should().BeTrue();

        workflowIdProp.ValueKind.Should().Be(JsonValueKind.String);
        Guid.TryParse(workflowIdProp.GetString(), out var parsedId).Should().BeTrue();
        parsedId.Should().Be(workflowId, because: "the body should carry the same workflow id the client targeted");

        modeProp.ValueKind.Should().Be(JsonValueKind.String);
        modeProp.GetString().Should().Be("Parallel");

        outcomeProp.ValueKind.Should().Be(JsonValueKind.String);
        outcomeProp.GetString().Should().Be("errored");

        messageProp.ValueKind.Should().Be(JsonValueKind.String);
        messageProp.GetString().Should().NotBeNullOrWhiteSpace();

        var response1 = await factory.Clock.RunUntilAsync(run1Task);
        response1.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Host_or_client_cancellation_does_not_surface_as_499()
    {
        var workflowId = await CreateTestWorkflowAsync(
            mode: "Parallel",
            maxConcurrentRuns: 5,
            maxQueuedRuns: 0,
            overflowBehavior: "Drop",
            durationMs: 100);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/workflows/{workflowId}/execute")
        {
            Content = JsonContent.Create(new { })
        };

        HttpResponseMessage? response = null;
        Exception? clientException = null;
        try
        {
            response = await client.SendAsync(request, cts.Token);
        }
        catch (TaskCanceledException ex)
        {
            clientException = ex;
        }
        catch (OperationCanceledException ex)
        {
            clientException = ex;
        }
        finally
        {
            response?.Dispose();
        }

        clientException.Should().NotBeNull(
            because: "a pre-cancelled HTTP request token must abort client-side rather than receive any HTTP status");
        if (response is not null)
        {
            ((int)response.StatusCode).Should().NotBe(499, because: "client/host cancellation must never produce 499");
        }
    }

    [Fact]
    public async Task Existing_404_path_still_works()
    {
        await factory.SeedHouseholdMemberAsync();

        var missingId = Guid.NewGuid();

        var response = await client.PostAsJsonAsync($"/api/workflows/{missingId}/execute", new { });
        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            because: "the WorkflowNotFoundException -> 404 mapping holds");
    }

    [Fact]
    public async Task Existing_400_path_still_works()
    {
        await factory.SeedHouseholdMemberAsync();

        var cyclicDefinition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "a", blockTypeId = "WaitForDuration", configuration = new { DurationMs = 1 } },
                new { id = "b", blockTypeId = "WaitForDuration", configuration = new { DurationMs = 1 } }
            },
            edges = new object[]
            {
                new { id = "ab", sourceNodeId = "a", targetNodeId = "b" },
                new { id = "ba", sourceNodeId = "b", targetNodeId = "a" }
            }
        });
        var createReq = new CreateWorkflowRequest(
            "cycle",
            "cyclic workflow definition",
            SeededWorkflow.WellFormed(cyclicDefinition),
            null,
            null,
            Mode: "Parallel",
            MaxConcurrentRuns: 1,
            MaxQueuedRuns: 0,
            OverflowBehavior: "Drop");
        var createResp = await client.PostAsJsonAsync("/api/workflows", createReq);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await createResp.Content.ReadCreatedDraftAsync();

        var executeResp = await client.PostAsJsonAsync($"/api/workflows/{created.Id}/execute", new { });
        executeResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            because: "the WorkflowValidationException -> 400 mapping holds");
    }
}
