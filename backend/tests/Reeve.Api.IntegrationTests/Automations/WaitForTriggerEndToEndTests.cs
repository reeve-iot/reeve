using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WaitForTriggerEndToEndTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;
    private readonly string _defaultUserName = TestAuthHandler.UserName;
    private readonly WakeOutcomeProbe _wakes;

    public WaitForTriggerEndToEndTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
        _wakes = new WakeOutcomeProbe(factory.Services);
    }

    public void Dispose()
    {
        _wakes.Dispose();
        TestAuthHandler.UserId = _defaultUserId;
        TestAuthHandler.UserName = _defaultUserName;
        _factory.Clock.Reset();
    }

    private string _triggerId = null!;

    private async Task<Guid> CreateWaitForTriggerWorkflowAsync(int timeoutSeconds = 30)
    {
        await _factory.SeedHouseholdMemberAsync();
        await _factory.GrantWorkflowsScriptingAsync();
        _triggerId = await WaitableTriggerSeed.CreateAsync(_client);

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
                    configuration = new { TriggerIds = _triggerId, TimeoutSeconds = timeoutSeconds },
                    position = new { x = 100, y = 100 }
                },
                new
                {
                    id = "log1",
                    blockTypeId = "CSharpScript",
                    configuration = new
                    {
                        Code = "Output[\"result\"] = Input[\"outcome\"];",
                        InputPorts = """[{"name":"outcome","type":"String"}]""",
                        OutputPorts = """[{"name":"result","type":"String"}]"""
                    },
                    position = new { x = 400, y = 100 }
                }
            },
            edges = new object[]
            {
                new { id = "c0", sourceNodeId = "in1", targetNodeId = "wait1", mappings = Array.Empty<object>() },
                new { id = "c1", sourceNodeId = "wait1", targetNodeId = "log1",
                    mappings = new[] { new { sourceOutput = "Outcome", targetInput = "outcome" } } }
            }
        });

        var response = await _client.PostAsJsonAsync("api/workflows",
            new CreateWorkflowRequest("WaitForTrigger E2E", null, SeededWorkflow.WellFormed(definition), null, null));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var wf = await response.Content.ReadCreatedWorkflowAsync();
        return wf!.Id;
    }

    private async Task<WorkflowSuspension?> GetSuspensionFromDbAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowSuspensions
            .AsNoTracking()
            .OrderByDescending(s => s.SuspendedAtUtc)
            .FirstOrDefaultAsync();
    }

    private async Task<WorkflowExecutionLog?> GetExecutionLogAsync(Guid executionLogId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == executionLogId);
    }

    private async Task<string> DescribeExecutionAsync(Guid executionLogId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await WorkflowExecutionDiagnostics.DescribeAsync(db, executionLogId);
    }

    private async Task<int> FireAsync(IReadOnlyDictionary<string, object?>? payload = null) =>
        (await _factory.Services.GetRequiredService<ReeveWorkflowWakeSource>()
            .WakeAndNameRunsWaitingForAsync(
                _triggerId,
                TriggerSyncRunner.BuildTriggerWakeData(Guid.NewGuid(), payload, DateTimeOffset.UtcNow, 4096),
                CancellationToken.None)).Count;

    [Fact]
    public async Task Smoke_suspend_fire_resume_complete_round_trip()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 60);
        var executeResponse = await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "suspended workflows return 200 OK with empty output (not 500)");

        await WaitForSuspensionAsync(maxWaitMs: 3000);
        var suspension = await GetSuspensionFromDbAsync();
        suspension.Should().NotBeNull("suspension row must exist after workflow hits wait_for_trigger block");
        suspension!.Status.Should().Be(WorkflowSuspensionStatus.Suspended);
        suspension.Kind.Should().Be(WorkflowSuspensionKind.WaitForTrigger);

        (await FireAsync()).Should().BeGreaterThan(0, "the waker is subscribed and one run is parked on it");

        await ExpectTheWakeTakenAsync();

        await WaitForExecutionToCompleteAsync(suspension.ExecutionLogId, maxWaitMs: ResumedSegmentMaxWaitMs);

        var log = await GetExecutionLogAsync(suspension.ExecutionLogId);
        log.Should().NotBeNull();
        log!.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
            "engine must re-enter after trigger fires and complete the workflow" + " | " + await DescribeExecutionAsync(log.Id)
            + " | " + _wakes.Describe());

        var updatedSuspension = await GetSuspensionFromDbAsync();
        updatedSuspension!.Status.Should().Be(WorkflowSuspensionStatus.Resumed);
    }

    [Fact]
    public async Task WaitForTrigger_resumes_on_satisfied_branch_with_trigger_data()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 60);
        var executeResponse = await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await WaitForSuspensionAsync(maxWaitMs: 3000);
        var suspension = await GetSuspensionFromDbAsync();
        suspension.Should().NotBeNull();

        await FireAsync(new Dictionary<string, object?> { ["event"] = "device_on" });

        await ExpectTheWakeTakenAsync();
        await WaitForExecutionToCompleteAsync(suspension!.ExecutionLogId, maxWaitMs: ResumedSegmentMaxWaitMs);

        var log = await GetExecutionLogAsync(suspension.ExecutionLogId);
        log!.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
            "should succeed via satisfied branch" + " | " + await DescribeExecutionAsync(log.Id)
            + " | " + _wakes.Describe());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == suspension.Id);
        row!.OutcomeJson.Should().Contain("satisfied");
    }
    [Fact]
    public async Task WaitForTrigger_resumes_on_timed_out_branch_when_timeout_elapses()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 2);
        var executeResponse = await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        await WaitForSuspensionAsync(maxWaitMs: 3000);
        var suspension = await GetSuspensionFromDbAsync();
        suspension.Should().NotBeNull();

        await WaitForExecutionToCompleteAsync(suspension!.ExecutionLogId, maxWaitMs: 30000);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == suspension.Id);
        row!.Status.Should().Be(WorkflowSuspensionStatus.TimedOut, "suspension should transition to TimedOut");
        row.OutcomeJson.Should().Contain("timed_out");

        var log = await GetExecutionLogAsync(suspension.ExecutionLogId);
        log!.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
            "engine re-entry completes the run (timed_out outcome, satisfied_branch would branch to timed_out path)" + " | " + await DescribeExecutionAsync(log.Id));
    }

    [Fact]
    public async Task A_row_four_callers_take_at_once_is_taken_by_exactly_one_of_them()
    {
        var workflowId = await CreateWaitForTriggerWorkflowAsync(timeoutSeconds: 60);
        await _client.PostAsJsonAsync($"api/workflows/{workflowId}/execute", new { });

        await WaitForSuspensionAsync(maxWaitMs: 3000);
        var suspension = await GetSuspensionFromDbAsync();
        suspension.Should().NotBeNull();

        var resumes = _factory.Services.GetRequiredService<IWorkflowSuspensionResumeStore>();

        var tasks = Enumerable.Range(0, 4)
            .Select(_ => resumes.TryResolveAsync(
                suspension!.Id, WorkflowSuspensionStatus.Resumed, """{"outcome":"satisfied"}""",
                DateTimeOffset.UtcNow, CancellationToken.None))
            .ToList();

        var results = await Task.WhenAll(tasks);

        var winners = results.Where(r => r != null).ToList();
        var losers = results.Where(r => r == null).ToList();

        winners.Should().HaveCount(1, "DB-level CAS UPDATE … WHERE status='Suspended' must yield exactly 1 winner");
        losers.Should().HaveCount(3);
    }

    private const int ResumedSegmentMaxWaitMs = 30000;

    private async Task ExpectTheWakeTakenAsync()
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(5000);
        while (DateTimeOffset.UtcNow < deadline && _wakes.Outcomes.Count == 0)
            await Task.Delay(50);

        _wakes.Outcomes.Should().Equal([DomainMetrics.SuspensionWakeOutcomeLabel.Taken],
            "the fire's own wake takes the row rather than holding it for a pass | " + _wakes.Describe());
    }

    private async Task WaitForSuspensionAsync(int maxWaitMs)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var s = await GetSuspensionFromDbAsync();
            if (s != null) return;
            await Task.Delay(100);
        }
    }

    private async Task WaitForExecutionToCompleteAsync(Guid executionLogId, int maxWaitMs)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var log = await GetExecutionLogAsync(executionLogId);
            if (log?.Status == WorkflowExecutionStatus.Succeeded ||
                log?.Status == WorkflowExecutionStatus.Failed)
                return;
            await Task.Delay(100);
        }
    }
}
