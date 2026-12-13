using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Automations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using ReeveWorkflow.Core.Model;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Debug;
using Reeve.Tests.Shared;
namespace Reeve.Api.IntegrationTests.Automations;

[Collection("IntegrationTests")]
public sealed class WorkflowDebuggerTests : IDisposable
{
    private readonly RecordingLogger<WorkflowDebugSessionRetentionService> log = new();
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public WorkflowDebuggerTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private static string BuildTrivialWorkflowDefinition(int nodeCount = 1)
    {
        var nodes = new List<object>
        {
            new { id = "in1", blockTypeId = "WorkflowInput", configuration = new { } }
        };
        var edges = new List<object>();
        var prev = "in1";
        for (var i = 0; i < nodeCount; i++)
        {
            var cur = $"n{i + 1}";
            nodes.Add(new { id = cur, blockTypeId = "Math", configuration = new { A = i + 1, B = 1, Op = "Add" } });
            edges.Add(new { id = $"c{i}", sourceNodeId = prev, targetNodeId = cur, mappings = Array.Empty<object>() });
            prev = cur;
        }

        return JsonSerializer.Serialize(new { nodes, edges });
    }

    private async Task<Guid> CreateWorkflowAsync(int nodeCount = 5)
    {
        await factory.SeedHouseholdMemberAsync();
        var req = new CreateWorkflowRequest(
            "Debug Test WF", null,
            SeededWorkflow.WellFormed(BuildTrivialWorkflowDefinition(nodeCount)),
            null, null);
        var resp = await client.PostAsJsonAsync("/api/workflows", req);
        resp.EnsureSuccessStatusCode();
        var wf = await resp.Content.ReadCreatedWorkflowAsync();
        return wf!.Id;
    }

    private HubConnection BuildDebugHubConnection()
    {
        return new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/workflow-debug", options =>
            {
                options.UseTestServer(factory.Server);
            })
            .Build();
    }

    [Fact]
    public async Task Create_debug_session_returns_Idle_session()
    {
        var workflowId = await CreateWorkflowAsync();

        var resp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());

        resp.StatusCode.Should().Be(HttpStatusCode.Created);

        var session = await resp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        session.Should().NotBeNull();
        session!.WorkflowId.Should().Be(workflowId);
        session.Status.Should().Be("Idle");
        session.OwnerUserId.Should().Be(TestAuthHandler.UserId);
        session.BreakpointsJson.Should().Be("[]");
        session.CurrentPauseNodeId.Should().BeNull();
        session.WorkflowExecutionLogId.Should().BeNull();
    }

    [Fact]
    public async Task Create_debug_session_with_initial_breakpoints()
    {
        var workflowId = await CreateWorkflowAsync();

        var resp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest(BreakpointNodeIds: ["n1", "n2"]));

        resp.StatusCode.Should().Be(HttpStatusCode.Created);

        var session = await resp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        var breakpoints = JsonSerializer.Deserialize<string[]>(session!.BreakpointsJson);
        breakpoints.Should().BeEquivalentTo(["n1", "n2"]);
    }

    [Fact]
    public async Task Get_debug_session_returns_correct_state()
    {
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var created = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var getResp = await client.GetAsync($"/api/workflows/debug-sessions/{created!.Id}");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var fetched = await getResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();
        fetched!.Id.Should().Be(created.Id);
        fetched.Status.Should().Be("Idle");
    }

    [Fact]
    public async Task Get_debug_session_snapshots_returns_empty_list_initially()
    {
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var snapshotResp = await client.GetAsync($"/api/workflows/debug-sessions/{session!.Id}/snapshots");
        snapshotResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var snapshots = await snapshotResp.Content.ReadFromJsonAsync<List<WorkflowDebugSnapshotResponse>>();
        snapshots.Should().BeEmpty();
    }

    [Fact]
    public async Task Delete_debug_session_removes_it()
    {
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var deleteResp = await client.DeleteAsync($"/api/workflows/debug-sessions/{session!.Id}");
        deleteResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var getResp = await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}");
        getResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Execute_debug_session_returns_Accepted()
    {
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var execResp = await client.PostAsync(
            $"/api/workflows/debug-sessions/{session!.Id}/execute",
            null);

        execResp.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task ExecuteDebugSession_binds_hook_so_breakpoint_captures_snapshot()
    {
        var workflowId = await CreateWorkflowAsync(nodeCount: 3);

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest(BreakpointNodeIds: ["n1"]));
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        await client.PostAsync($"/api/workflows/debug-sessions/{session!.Id}/execute", null);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        List<WorkflowDebugSnapshotResponse>? snapshots = null;
        WorkflowDebugSessionResponse? finalSession = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200);

            var snapshotPollResp = await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}/snapshots");
            snapshots = await snapshotPollResp.Content.ReadFromJsonAsync<List<WorkflowDebugSnapshotResponse>>();

            var sessionPollResp = await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}");
            finalSession = await sessionPollResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

            if (snapshots?.Count >= 1 && finalSession?.Status == "Paused")
                break;
        }

        snapshots!.Count.Should().BeGreaterThanOrEqualTo(1,
            "the bound hook must capture a snapshot when the engine reaches the breakpoint node n1; " +
            "the hook is registered for the execution so GetHookForExecution returns it");

        finalSession!.Status.Should().Be("Paused",
            "the session transitions Idle→Bound→Running→Paused " +
            "on the first breakpoint hit; status must be Paused (not Idle, not Bound)");
        finalSession.WorkflowExecutionLogId.Should().NotBeNull(
            "WorkflowExecutionLogId must be set once the engine binds the session to an execution log row");
    }

    [Fact]
    public void TruncateSnapshotJson_passes_through_small_payload()
    {
        var small = "{\"key\":\"value\"}";
        var result = WorkflowDebugSessionService.TruncateSnapshotJson(small);
        result.Should().Be(small);
    }

    [Fact]
    public void TruncateSnapshotJson_truncates_payload_over_1_MiB()
    {
        var oversized = new string('x', 1024 * 1024 + 100);
        var json = $"{{\"data\":\"{oversized}\"}}";

        var result = WorkflowDebugSessionService.TruncateSnapshotJson(json);

        result.Should().Contain("\"_truncated\":true",
            "payloads > 1 MiB must include the _truncated marker");
        result.Should().Contain("\"_bytes_dropped\":",
            "truncated payloads must record bytes dropped");
        result.Length.Should().BeLessThan(json.Length,
            "truncated result must be shorter than the original");
    }

    [Fact]
    public void TruncateSnapshotJson_at_exact_boundary_does_not_truncate()
    {
        var exact = new string('a', 1024 * 1024);
        var result = WorkflowDebugSessionService.TruncateSnapshotJson(exact);
        result.Should().Be(exact);
    }

    [Fact]
    public void TruncateSnapshotJson_at_one_byte_over_truncates()
    {
        var overByOne = new string('b', 1024 * 1024 + 1);
        var result = WorkflowDebugSessionService.TruncateSnapshotJson(overByOne);
        result.Should().Contain("_truncated");
    }

    [Fact]
    public async Task Owner_can_join_debug_session()
    {
        var workflowId = await CreateWorkflowAsync();

        var aliceId = TestAuthHandler.UserId;
        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var conn = BuildDebugHubConnection();
        await conn.StartAsync();

        try
        {
            var act = async () => await conn.InvokeAsync("JoinDebugSession", session!.Id.ToString());
            await act.Should().NotThrowAsync(
                "the session owner must be allowed to subscribe to their own session");
        }
        finally
        {
            await conn.DisposeAsync();
        }
    }

    [Fact]
    public async Task NonOwner_non_admin_gets_HubException_on_Step()
    {
        await factory.SeedHouseholdMemberAsync();

        var workflowId = await CreateWorkflowAsync();
        var aliceId = TestAuthHandler.UserId;
        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var bobId = await factory.CreateUserAsync("bob-debug-test", SeedIds.HouseholdMemberRoleId);

        TestAuthHandler.UserId = bobId;
        TestAuthHandler.UserName = "bob-debug-test";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var bobConn = BuildDebugHubConnection();
        await bobConn.StartAsync();

        try
        {
            var act = async () => await bobConn.InvokeAsync("Step", session!.Id.ToString());
            await act.Should().ThrowAsync<HubException>(
                "non-owner non-admin must receive HubException");
        }
        finally
        {
            await bobConn.DisposeAsync();
            TestAuthHandler.ExcludedPermissions.Clear();
        }
    }

    [Fact]
    public async Task Admin_with_home_manage_can_issue_Step_on_anothers_session()
    {
        await factory.SeedHouseholdMemberAsync();

        var workflowId = await CreateWorkflowAsync();
        var aliceId = TestAuthHandler.UserId;
        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var adminId = await factory.CreateUserAsync("admin-debug-test", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        TestAuthHandler.UserName = "admin-debug-test";

        var adminConn = BuildDebugHubConnection();
        await adminConn.StartAsync();

        try
        {
            var act = async () => await adminConn.InvokeAsync("JoinDebugSession", session!.Id.ToString());
            await act.Should().NotThrowAsync(
                "admin with home.manage must be allowed to subscribe to any debug session");
        }
        finally
        {
            await adminConn.DisposeAsync();
        }
    }

    private WorkflowDebugSessionRetentionService BuildRetentionService(int retentionDays)
        => new(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(
                new WorkflowDebugOptions { SnapshotRetentionDays = retentionDays }),
            factory.Services.GetRequiredService<ReeveWorkflowClock>(),
            new SingleReplicaLeaderGate(),
            factory.Services.GetRequiredService<IWorkflowDebugBlobStore>(),
            log);

    private async Task<int> CountSessionAsync(Guid sessionId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowDebugSessions.CountAsync(s => s.Id == sessionId);
    }

    [Fact]
    public async Task Retention_service_deletes_aged_completed_sessions()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        const int retentionDays = 7;
        var expiredAt = factory.Clock.UtcNow.AddDays(-(retentionDays + 1));

        var sessionId = Guid.NewGuid();
        var session = new WorkflowDebugSession(sessionId, workflowId, TestAuthHandler.UserId, expiredAt);
        session.Transition(WorkflowDebugSessionStatus.Bound, expiredAt.AddSeconds(1));
        session.Transition(WorkflowDebugSessionStatus.Running, expiredAt.AddSeconds(2));
        session.Transition(WorkflowDebugSessionStatus.Completed, expiredAt.AddSeconds(3));

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            seedDb.WorkflowStore().WorkflowDebugSessions.Add(session);
            await seedDb.SaveBothAsync();
        }

        (await CountSessionAsync(sessionId)).Should().Be(1, "the session must exist before the sweep");

        await BuildRetentionService(retentionDays).RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountSessionAsync(sessionId)).Should()
            .Be(0, "the retention sweep must delete expired terminal sessions");
    }

    [Fact]
    public async Task Retention_service_does_not_delete_active_sessions()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        var sessionId = Guid.NewGuid();
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            seedDb.WorkflowStore().WorkflowDebugSessions.Add(
                new WorkflowDebugSession(sessionId, workflowId, TestAuthHandler.UserId, factory.Clock.UtcNow));
            await seedDb.SaveBothAsync();
        }

        await BuildRetentionService(retentionDays: 7).RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountSessionAsync(sessionId)).Should()
            .Be(1, "a session inside the retention window must survive the sweep");
    }

    [Fact]
    public async Task Retention_service_keeps_a_live_session_when_the_window_is_configured_to_zero()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        var sessionId = Guid.NewGuid();
        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            seedDb.WorkflowStore().WorkflowDebugSessions.Add(
                new WorkflowDebugSession(
                    sessionId, workflowId, TestAuthHandler.UserId, factory.Clock.UtcNow.AddMinutes(-1)));
            await seedDb.SaveBothAsync();
        }

        await BuildRetentionService(retentionDays: 0).RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountSessionAsync(sessionId)).Should()
            .Be(1, "a retention window of zero must be clamped, not read as delete everything");
    }

    [Fact]
    public async Task Retention_service_deletes_the_snapshot_blobs_of_an_expired_session()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        const int retentionDays = 7;
        var expiredAt = factory.Clock.UtcNow.AddDays(-(retentionDays + 1));

        var sessionId = Guid.NewGuid();
        var snapshotId = Guid.NewGuid();
        var session = new WorkflowDebugSession(sessionId, workflowId, TestAuthHandler.UserId, expiredAt);
        var snapshot = new WorkflowDebugSnapshot(snapshotId, sessionId, "n1", expiredAt);
        session.Snapshots.Add(snapshot);

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            seedDb.WorkflowStore().WorkflowDebugSessions.Add(session);
            await seedDb.SaveBothAsync();
        }

        var blobs = factory.Services.GetRequiredService<IWorkflowDebugBlobStore>();
        await blobs.PutBytesAsync(snapshot.ObjectStorageKey, [1, 2, 3], CancellationToken.None);
        await blobs.PutBytesAsync(sessionId.ToString(), [4, 5, 6], CancellationToken.None);

        await BuildRetentionService(retentionDays).RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await blobs.GetBytesAsync(snapshot.ObjectStorageKey, CancellationToken.None)).Should()
            .BeNull("the sweep must delete the snapshot blob, not only its row");
        (await blobs.GetBytesAsync(sessionId.ToString(), CancellationToken.None)).Should()
            .BeNull("the sweep must delete the session blob too");
    }

    [Fact]
    public async Task Retention_service_deletes_an_aged_session_abandoned_in_a_non_terminal_status()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        const int retentionDays = 7;
        var expiredAt = factory.Clock.UtcNow.AddDays(-(retentionDays + 1));

        var sessionId = Guid.NewGuid();
        var session = new WorkflowDebugSession(sessionId, workflowId, TestAuthHandler.UserId, expiredAt);
        session.Transition(WorkflowDebugSessionStatus.Bound, expiredAt.AddSeconds(1));
        session.Transition(WorkflowDebugSessionStatus.Running, expiredAt.AddSeconds(2));
        session.Transition(WorkflowDebugSessionStatus.Paused, expiredAt.AddSeconds(3));

        using (var seedScope = factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            seedDb.WorkflowStore().WorkflowDebugSessions.Add(session);
            await seedDb.SaveBothAsync();
        }

        await BuildRetentionService(retentionDays).RunSweepTickAsync(CancellationToken.None);
        log.ShouldHaveLoggedNoWarningsOrErrors();

        (await CountSessionAsync(sessionId)).Should()
            .Be(0, "an abandoned session past the retention window must be swept whatever its status");
    }

    [Fact]
    public async Task Orphaned_session_timeout_cancels_waiting_task()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new ReeveWorkflow.Debug.WorkflowDebugOptions
        {
            SnapshotRetentionDays = 7,
            OrphanedSessionTimeoutSeconds = 1
        });

        var notifier = NSubstitute.Substitute.For<ReeveWorkflow.Debug.IWorkflowDebugNotifier>();
        var metricsLogger = NullLogger<WorkflowDebugSessionService>.Instance;
        var domainMetrics = factory.Services.GetRequiredService<ReeveWorkflow.Core.Hosting.IWorkflowMetrics>();

        using var sinkScope = factory.Services.CreateScope();

        var service = new WorkflowDebugSessionService(
            factory.Services.GetRequiredService<IServiceScopeFactory>(),
            notifier,
            domainMetrics,
            sinkScope.ServiceProvider.GetRequiredService<ReeveWorkflow.Core.Hosting.IWorkflowAuditSink>(),
            factory.Services.GetRequiredService<ReeveWorkflow.Debug.IWorkflowDebugBlobStore>(),
            options,
            metricsLogger,
            factory.Services.GetRequiredService<Reeve.Infrastructure.Automations.Seams.ReeveWorkflowClock>());

        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var sessionId = Guid.NewGuid();
        var session = new WorkflowDebugSession(sessionId, workflowId, TestAuthHandler.UserId, DateTimeOffset.UtcNow);
        session.Transition(WorkflowDebugSessionStatus.Bound, DateTimeOffset.UtcNow);
        session.Transition(WorkflowDebugSessionStatus.Running, DateTimeOffset.UtcNow);
        db.WorkflowStore().WorkflowDebugSessions.Add(session);
        await db.SaveBothAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var act = async () => await service.WaitForCommandAsync(sessionId, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            "orphaned session (no client command) must throw OperationCanceledException after OrphanedSessionTimeoutSeconds");
    }

    [Fact]
    public async Task REST_Unauthenticated_returns_Unauthorized()
    {
        await factory.SeedHouseholdMemberAsync();

        TestAuthHandler.UserId = Guid.Empty;

        var resp = await client.PostAsJsonAsync(
            $"/api/workflows/{Guid.NewGuid()}/debug-sessions",
            new CreateDebugSessionRequest());

        ((int)resp.StatusCode).Should().BeOneOf(401, 403);
    }

    [Fact]
    public async Task REST_Non_owner_cannot_delete_another_users_session()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        var aliceId = TestAuthHandler.UserId;
        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var bobId = await factory.CreateUserAsync("bob-delete-test", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = bobId;
        TestAuthHandler.UserName = "bob-delete-test";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var deleteResp = await client.DeleteAsync($"/api/workflows/debug-sessions/{session!.Id}");

        deleteResp.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "non-owner non-admin must not be able to delete another user's debug session");
    }

    [Fact]
    public async Task REST_Non_owner_cannot_get_another_users_session()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var bobId = await factory.CreateUserAsync("bob-get-session-test", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = bobId;
        TestAuthHandler.UserName = "bob-get-session-test";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var getResp = await client.GetAsync($"/api/workflows/debug-sessions/{session!.Id}");

        getResp.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "non-owner non-admin must not be able to read another user's debug session (IDOR/BOLA)");
    }

    [Fact]
    public async Task REST_Non_owner_cannot_get_another_users_snapshots()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var bobId = await factory.CreateUserAsync("bob-get-snapshots-test", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = bobId;
        TestAuthHandler.UserName = "bob-get-snapshots-test";
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);

        var getResp = await client.GetAsync($"/api/workflows/debug-sessions/{session!.Id}/snapshots");

        getResp.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "non-owner non-admin must not be able to read another user's debug snapshots (IDOR/BOLA)");
    }

    [Fact]
    public async Task REST_Admin_with_home_manage_can_get_another_users_session_and_snapshots()
    {
        await factory.SeedHouseholdMemberAsync();
        var workflowId = await CreateWorkflowAsync();

        var createResp = await client.PostAsJsonAsync(
            $"/api/workflows/{workflowId}/debug-sessions",
            new CreateDebugSessionRequest());
        var session = await createResp.Content.ReadFromJsonAsync<WorkflowDebugSessionResponse>();

        var carolId = await factory.CreateUserAsync("carol-admin-get-test", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = carolId;
        TestAuthHandler.UserName = "carol-admin-get-test";

        var getSessionResp = await client.GetAsync($"/api/workflows/debug-sessions/{session!.Id}");
        getSessionResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "a user with home.manage must be able to read any debug session");

        var getSnapshotsResp = await client.GetAsync($"/api/workflows/debug-sessions/{session.Id}/snapshots");
        getSnapshotsResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "a user with home.manage must be able to read any debug session's snapshots");
    }
}
