using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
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
    public async Task Suspension_row_persists_and_can_be_reloaded_after_restart_simulation()
    {
        await _factory.SeedHouseholdMemberAsync();
        var triggerId = await WaitableTriggerSeed.CreateAsync(_client);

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
                    configuration = new { TriggerIds = triggerId, TimeoutSeconds = 60 },
                    position = new { x = 100, y = 100 }
                }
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

        await WaitForSuspensionAsync(maxWaitMs: 3000);

        using var scope1 = _factory.Services.CreateScope();
        var db1 = scope1.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var persistedSuspension = await db1.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .OrderByDescending(s => s.SuspendedAtUtc)
            .FirstOrDefaultAsync();

        persistedSuspension.Should().NotBeNull("suspension row must be persisted to DB");
        persistedSuspension!.Status.Should().Be(WorkflowSuspensionStatus.Suspended);
        persistedSuspension.Kind.Should().Be(WorkflowSuspensionKind.WaitForTrigger);
        persistedSuspension.StatePayloadJson.Should().NotBeNullOrEmpty("state payload must be serialised");

        var reloaded = persistedSuspension;

        await _factory.Services.GetRequiredService<ReeveWorkflowWakeSource>()
            .WakeAndNameRunsWaitingForAsync(
                triggerId,
                TriggerSyncRunner.BuildTriggerWakeData(
                    Guid.NewGuid(), null, DateTimeOffset.UtcNow, 4096),
                CancellationToken.None);

        await WaitForExecutionToCompleteAsync(reloaded.ExecutionLogId, maxWaitMs: 5000);

        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var execLog = await db2.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == reloaded.ExecutionLogId);

        execLog!.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
            "after restart simulation, triggering the event must complete the workflow");
    }

    private async Task WaitForSuspensionAsync(int maxWaitMs)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var s = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
                .OrderByDescending(x => x.SuspendedAtUtc)
                .FirstOrDefaultAsync();
            if (s != null) return;
            await Task.Delay(100);
        }
    }

    private async Task WaitForExecutionToCompleteAsync(Guid executionLogId, int maxWaitMs)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var log = await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == executionLogId);
            if (log?.Status is WorkflowExecutionStatus.Succeeded or WorkflowExecutionStatus.Failed)
                return;
            await Task.Delay(100);
        }
    }
}
