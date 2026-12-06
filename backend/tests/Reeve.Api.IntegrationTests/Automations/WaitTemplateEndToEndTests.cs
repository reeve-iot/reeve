using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Automations;
using ReeveWorkflow.Core.Expressions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WaitTemplateEndToEndTests : IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;
    private readonly string _defaultUserName = TestAuthHandler.UserName;

    public WaitTemplateEndToEndTests(ReeveApiFactory factory)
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

    private async Task<Guid> CreateWaitTemplateWorkflowAsync(string expression, int timeoutSeconds = 30, int? pollOverride = null)
    {
        await _factory.SeedHouseholdMemberAsync();
        await _factory.GrantWorkflowsScriptingAsync();

        var config = new Dictionary<string, object>
        {
            ["Expression"] = expression,
            ["TimeoutSeconds"] = timeoutSeconds
        };
        if (pollOverride.HasValue)
            config["PollIntervalSecondsOverride"] = pollOverride.Value;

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
                    blockTypeId = "WaitTemplate",
                    configuration = config,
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
            new CreateWorkflowRequest("WaitTemplate E2E", null, SeededWorkflow.WellFormed(definition), null, null));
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

    private async Task WaitForSuspensionAsync(int maxWaitMs = 3000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var s = await GetSuspensionFromDbAsync();
            if (s != null) return;
            await Task.Delay(100);
        }
    }

    private async Task WaitForExecutionToCompleteAsync(Guid executionLogId, int maxWaitMs = 5000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var log = await GetExecutionLogAsync(executionLogId);
            if (log?.Status is WorkflowExecutionStatus.Succeeded or WorkflowExecutionStatus.Failed)
                return;
            await Task.Delay(100);
        }
    }

    private async Task<WorkflowSuspension> CreateAndSuspendWaitTemplateAsync(
        string expression,
        int timeoutSeconds = 30,
        int? pollOverride = null)
    {
        var wfId = await CreateWaitTemplateWorkflowAsync(expression, timeoutSeconds, pollOverride);

        var executeResponse = await _client.PostAsJsonAsync($"api/workflows/{wfId}/execute", new { });
        executeResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "suspended workflows return 200 OK with empty output");

        await WaitForSuspensionAsync(maxWaitMs: 5000);
        var row = await GetSuspensionFromDbAsync();
        row.Should().NotBeNull("engine must persist a WorkflowSuspension row when WaitTemplate suspends");
        row!.Kind.Should().Be(WorkflowSuspensionKind.WaitTemplate);
        row.Status.Should().Be(WorkflowSuspensionStatus.Suspended);
        return row;
    }

    [Fact]
    public async Task Real_engine_path_suspends_via_WaitTemplate_then_polls_and_resumes()
    {
        var suspension = await CreateAndSuspendWaitTemplateAsync(
            expression: "expr:1 == 1",
            timeoutSeconds: 60,
            pollOverride: 5);

        await WaitForExecutionToCompleteAsync(suspension.ExecutionLogId, maxWaitMs: 15_000);

        var log = await GetExecutionLogAsync(suspension.ExecutionLogId);
        log.Should().NotBeNull();
        log!.Status.Should().Be(WorkflowExecutionStatus.Succeeded,
            "real engine path: WaitTemplate must suspend AND poll-timer resume must complete the run" + " | " + await DescribeExecutionAsync(log.Id));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var finalRow = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == suspension.Id);
        finalRow!.Status.Should().Be(WorkflowSuspensionStatus.Resumed);
        finalRow.OutcomeJson.Should().Contain("satisfied");
        finalRow.OutcomeJson.Should().Contain("\"_resumeReason\":\"poll\"",
            "outcome must record the poll resume path so audit events route correctly");
    }
    [Fact]
    public async Task WaitTemplate_resumes_with_timed_out_when_no_satisfying_event()
    {
        var suspension = await CreateAndSuspendWaitTemplateAsync(
            expression: "expr:1 == 2",
            timeoutSeconds: 2);

        await WaitForExecutionToCompleteAsync(suspension.ExecutionLogId, maxWaitMs: 30_000);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.WorkflowStore().WorkflowSuspensions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == suspension.Id);
        row!.Status.Should().Be(WorkflowSuspensionStatus.TimedOut);
        row.OutcomeJson.Should().Contain("timed_out");
    }
}
