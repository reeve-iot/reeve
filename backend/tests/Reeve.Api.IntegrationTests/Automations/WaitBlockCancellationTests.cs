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
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Core.Execution;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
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
    public async Task CancelByExecution_transitions_suspension_to_Cancelled()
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
            new CreateWorkflowRequest("Cancellation Test WF", null, SeededWorkflow.WellFormed(definition), null, null));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await createResp.Content.ReadCreatedWorkflowAsync();

        var execResp = await _client.PostAsJsonAsync($"api/workflows/{wf!.Id}/execute", new { });
        execResp.StatusCode.Should().Be(HttpStatusCode.OK);

        await WaitForSuspensionAsync(maxWaitMs: 3000);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var suspension = await db.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .OrderByDescending(s => s.SuspendedAtUtc)
            .FirstOrDefaultAsync();

        suspension.Should().NotBeNull();
        suspension!.Status.Should().Be(WorkflowSuspensionStatus.Suspended);

        var suspensionService = _factory.Services.GetRequiredService<IWorkflowSuspensionService>();
        var cancelled = await suspensionService.CancelByExecutionAsync(suspension.ExecutionLogId);
        cancelled.Should().Be(1, "one suspension should be cancelled");

        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db2.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == suspension.Id);

        row!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled,
            "CancelByExecutionAsync must transition the suspension to Cancelled");
        row.OutcomeJson.Should().Contain("cancelled");

        var resumes = _factory.Services.GetRequiredService<IWorkflowSuspensionResumeStore>();
        (await resumes.TryResolveAsync(
                suspension.Id, WorkflowSuspensionStatus.Resumed, """{"outcome":"satisfied"}""",
                DateTimeOffset.UtcNow, CancellationToken.None))
            .Should().BeNull("cancelled suspension must not be resumable");
    }

    [Fact]
    public async Task CancelByExecution_tears_down_poll_timer_for_template_suspension()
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
                    configuration = new { TriggerIds = triggerId, TimeoutSeconds = 120 },
                    position = new { x = 100, y = 100 }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "wait1", mappings = Array.Empty<object>() }
            }
        });

        var createResp = await _client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("Template Cancel Scaffold WF", null, SeededWorkflow.WellFormed(definition), null, null));
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await createResp.Content.ReadCreatedWorkflowAsync();

        await _client.PostAsJsonAsync($"api/workflows/{wf!.Id}/execute", new { });

        await WaitForSuspensionAsync(maxWaitMs: 5000);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var scaffoldSuspension = await db.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .OrderByDescending(s => s.SuspendedAtUtc)
            .FirstOrDefaultAsync();

        scaffoldSuspension.Should().NotBeNull("scaffold WaitForTrigger must have suspended");

        var suspensionService = _factory.Services.GetRequiredService<IWorkflowSuspensionService>();
        var wtSuspension = await suspensionService.SuspendAsync(new SuspendRequest
        {
            ExecutionLogId = scaffoldSuspension!.ExecutionLogId,
            WorkflowId = scaffoldSuspension.WorkflowId,
            BlockId = "wait2_template_scaffold",
            Kind = WorkflowSuspensionKind.WaitTemplate,
            ConfigJson = """{"expression":"expr:1 == 2","pollIntervalSecondsOverride":5}""",
            StatePayloadJson = scaffoldSuspension.StatePayloadJson,
            SuspendedAtUtc = DateTimeOffset.UtcNow,
            TimeoutAtUtc = DateTimeOffset.UtcNow.AddSeconds(60)
        });

        var wtSuspensionId = wtSuspension.Id;

        await suspensionService.CancelByExecutionAsync(wtSuspension.ExecutionLogId);

        using var scope2 = _factory.Services.CreateScope();
        var db2 = scope2.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db2.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == wtSuspensionId);

        row!.Status.Should().Be(WorkflowSuspensionStatus.Cancelled,
            "poll timer suspension must transition to Cancelled on cancellation");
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
}
