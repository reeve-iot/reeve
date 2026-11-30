using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Security;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Execution;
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
        using var host = HostWithTheShippedEgressAllowlist(_ => { });

        var retries = await RetriesOfABlockedRequestAsync(host);

        retries.Should().Be(0,
            "HttpRequest declares itself non-idempotent, and this host gates retry on that unless told otherwise");
    }

    [Fact]
    public async Task A_deployment_that_turned_the_rule_off_retries_that_block()
    {
        using var host = HostWithTheShippedEgressAllowlist(builder =>
            builder.UseSetting("Workflow:Engine:RetryOnlyIdempotentBlocks", "false"));

        var retries = await RetriesOfABlockedRequestAsync(host);

        retries.Should().Be(3, "with the rule off a silent node is retried on this failure whatever its block declares, three times after the first");
    }

    private WebApplicationFactory<Program> HostWithTheShippedEgressAllowlist(Action<IWebHostBuilder> configure) =>
        factory.WithWebHostBuilder(builder =>
        {
            configure(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IEgressAllowlistProvider>();
                services.AddSingleton<IEgressAllowlistProvider>(sp => sp.GetRequiredService<EgressAllowlistProvider>());
            });
        });

    private async Task<int> RetriesOfABlockedRequestAsync(WebApplicationFactory<Program> host)
    {
        await factory.SeedHouseholdMemberAsync();
        using var client = host.CreateClient();
        var workflowId = await CreateWorkflowAsync(client);

        var engine = host.Services.GetRequiredService<IWorkflowEngine>();
        using (WorkflowRunObservationScope.Push(new WorkflowRunObservation { RecordLogEntries = true }))
        {
            var run = () => engine.ExecuteAsync(workflowId, fire: null, inputParameters: null);

            (await run.Should().ThrowAsync<WorkflowNodeExecutionException>())
                .WithInnerException<HttpRequestException>().WithMessage("*blocked by the SSRF egress guard*");
        }

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .SingleAsync(l => l.WorkflowId == workflowId);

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
