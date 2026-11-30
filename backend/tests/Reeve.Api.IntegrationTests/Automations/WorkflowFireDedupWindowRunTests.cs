using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Abstractions;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowFireDedupWindowRunTests : IDisposable
{
    private readonly ReeveApiFactory factory;

    public WorkflowFireDedupWindowRunTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => factory.Clock.Reset();

    [Fact]
    public async Task A_repeat_of_one_event_after_the_window_the_deployment_set_starts_a_new_run()
    {
        using var host = Clustered(windowSeconds: "1");

        var runs = await RunsOfAnEventRepeatedAfterAsync(host, TimeSpan.FromSeconds(2));

        runs.Should().Be(2, "the claim a one-second window took has expired two seconds later");
    }

    [Fact]
    public async Task On_a_deployment_that_says_nothing_a_repeat_six_seconds_later_starts_a_new_run()
    {
        using var host = Clustered(windowSeconds: null);

        var runs = await RunsOfAnEventRepeatedAfterAsync(host, TimeSpan.FromSeconds(6));

        runs.Should().Be(2,
            "the host's documented window is five seconds, and the package's ten would swallow this repeat");
    }

    private WebApplicationFactory<Program> Clustered(string? windowSeconds) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Coordination:Clustered", "true");
            builder.UseSetting("Workflow:Engine:ReplicaId", "fire-dedup-host");
            if (windowSeconds is not null)
            {
                builder.UseSetting("Workflow:Engine:FireDedupWindowSeconds", windowSeconds);
            }
        });

    private async Task<int> RunsOfAnEventRepeatedAfterAsync(WebApplicationFactory<Program> host, TimeSpan delay)
    {
        await factory.SeedHouseholdMemberAsync();
        using var client = host.CreateClient();
        var workflowId = await CreateParallelWorkflowAsync(client);
        var engine = host.Services.GetRequiredService<IWorkflowEngine>();
        var fire = new WorkflowFire { DedupKey = $"state:{Guid.NewGuid():N}|obs:2026-09-16T10:00:00.0000000Z" };

        await engine.ExecuteAsync(workflowId, fire, inputParameters: null);
        await engine.ExecuteAsync(workflowId, fire, inputParameters: null);

        (await RunsAsync(host, workflowId)).Should().Be(1, "a sibling's copy of the same event is collapsed");

        await Task.Delay(delay);
        await engine.ExecuteAsync(workflowId, fire, inputParameters: null);

        return await RunsAsync(host, workflowId);
    }

    private static async Task<int> RunsAsync(WebApplicationFactory<Program> host, Guid workflowId)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().CountAsync(l => l.WorkflowId == workflowId);
    }

    private static async Task<Guid> CreateParallelWorkflowAsync(HttpClient client)
    {
        var definition = JsonSerializer.Serialize(new
        {
            nodes = new object[] { new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } } },
            edges = Array.Empty<object>(),
        });

        var response = await client.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest(
            "Fire dedup window", null, SeededWorkflow.WellFormed(definition), null, null,
            Mode: "Parallel", MaxConcurrentRuns: 5, MaxQueuedRuns: 0, OverflowBehavior: "Drop"));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadCreatedWorkflowAsync())!.Id;
    }
}
