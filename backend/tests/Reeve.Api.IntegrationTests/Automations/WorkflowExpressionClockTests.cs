using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowExpressionClockTests : IDisposable
{
    private static readonly DateTimeOffset HostInstant = new(2031, 7, 1, 3, 15, 0, TimeSpan.Zero);

    private readonly ReeveApiFactory factory;

    public WorkflowExpressionClockTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    [Fact]
    public async Task A_runs_now_is_the_hosts_clock()
    {
        await factory.SeedHouseholdMemberAsync();
        using var client = factory.CreateClient();
        var workflowId = await CreateWorkflowAsync(client);
        factory.Clock.UtcNow = HostInstant;

        var response = await client.PostAsJsonAsync($"/api/workflows/{workflowId}/execute", new { });

        response.EnsureSuccessStatusCode();
        using var outputs = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        outputs.RootElement.GetProperty("epoch").GetInt64().Should().Be(HostInstant.ToUnixTimeSeconds(),
            "an expression reads the clock the rest of the backend reads, which a test or the e2e stack can set");
    }

    private static async Task<Guid> CreateWorkflowAsync(HttpClient client)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new { id = "now1", blockTypeId = "Expression", configuration = new { Expression = "expr:${now.epoch}" } },
                new { id = "out1", blockTypeId = "WorkflowOutput", configuration = new { } },
            },
            edges = new object[]
            {
                new { id = "c1", sourceNodeId = "in1", targetNodeId = "now1", mappings = new { } },
                new
                {
                    id = "c2", sourceNodeId = "now1", targetNodeId = "out1",
                    mappings = new { epoch = new { type = "direct", sourceOutputName = "Result" } },
                },
            },
        });
        var outputParameters = JsonSerializer.Serialize(new[] { new { name = "epoch", type = "Int" } });

        var response = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Clock", "Returns the instant its run reads", SeededWorkflow.WellFormed(definition), null, outputParameters));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }
}
