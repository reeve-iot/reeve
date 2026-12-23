using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowRetryRuleRunTests : IDisposable
{
    private readonly ReeveApiFactory factory;

    public WorkflowRetryRuleRunTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    [Fact]
    public async Task A_block_that_cannot_be_repeated_runs_once_on_a_deployment_that_says_nothing()
    {
        var retries = await RetriesOfAFailingRequestAsync(factory);

        retries.Should().Be(0,
            "HttpRequest declares itself non-idempotent, and this host gates retry on that unless told otherwise");
    }

    internal static async Task<int> RetriesOfAFailingRequestAsync(ReeveApiFactory factory)
    {
        await factory.SeedHouseholdMemberAsync();
        using var client = factory.CreateClient();
        var workflowId = await CreateWorkflowAsync(client);

        using var response = await factory.Clock.RunUntilAsync(client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { }));
        response.EnsureSuccessStatusCode();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .SingleAsync(l => l.WorkflowId == workflowId);
        log.Status.Should().Be(WorkflowExecutionStatus.Failed);

        return await db.WorkflowStore().WorkflowExecutionLogEntries.AsNoTracking()
            .CountAsync(e => e.ExecutionLogId == log.Id && e.Message.StartsWith("Retrying block"));
    }

    private static async Task<Guid> CreateWorkflowAsync(HttpClient client)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } },
                new
                {
                    id = "http1",
                    blockTypeId = "HttpRequest",
                    configuration = new
                    {
                        Url = "http://127.0.0.1:9/",
                        Method = "GET",
                        ThrowOnFailure = true,
                        retryBackoffSeconds = 0.01,
                    },
                },
            },
            edges = new object[]
            {
                new { id = "c1", sourceNodeId = "in1", targetNodeId = "http1", mappings = Array.Empty<object>() },
            },
        });

        var response = await client.PostAsJsonAsync("/api/workflows",
            new CreateWorkflowRequest("Retry rule", "A request the egress guard refuses", SeededWorkflow.WellFormed(definition), null, null));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }
}
