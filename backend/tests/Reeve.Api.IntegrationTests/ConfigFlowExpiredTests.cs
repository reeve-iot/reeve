using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.ConfigFlow;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ConfigFlowExpiredTests
{
    private readonly ReeveApiFactory factory;

    public ConfigFlowExpiredTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> CreateAdminUserAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = id;
        return id;
    }

    private static async Task<string> StartFlowAsync(HttpClient client)
    {
        var resp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        resp.IsSuccessStatusCode.Should().BeTrue("flow start must succeed");
        var body = await resp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        return body!.FlowId;
    }

    private async Task<int> CountExpiredAuditsAsync(Guid userId, string flowId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entries = await db.AuditEntries
            .AsNoTracking()
            .Where(e => e.UserId == userId && e.EventType == "plugin.configflow.expired")
            .Select(e => e.MetadataJson)
            .ToListAsync();
        return entries.Count(m => m is not null && m.Contains(flowId));
    }

    private static async Task MakeDueAsync(IServiceProvider services, params string[] flowIds)
    {
        var clock = services.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        var redisDb = services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        foreach (var flowId in flowIds)
        {
            await redisDb.SortedSetAddAsync(
                RedisConfigFlowStore.DeadlinesKey, flowId, clock.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds());
        }
    }

    [Fact]
    public async Task Explicit_abort_followed_by_a_sweep_emits_no_expired_audit()
    {
        var userId = await CreateAdminUserAsync("probe-tombstone-guard");
        var client = factory.CreateClient();
        var flowId = await StartFlowAsync(client);

        using var scope = factory.Services.CreateScope();
        var reconciler = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);

        await reconciler.ReconcileAsync(CancellationToken.None);
        (await CountExpiredAuditsAsync(userId, flowId)).Should().Be(0);

        var abortResp = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var redisConn = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        var redisDb = redisConn.GetDatabase();
        (await redisDb.KeyExistsAsync(ConfigFlowOrchestrator.TombstoneKey(flowId)))
            .Should().BeTrue("the end claim must be present after Abort");

        await MakeDueAsync(scope.ServiceProvider, flowId);
        await reconciler.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userId, flowId))
            .Should().Be(0,
                "the abort decided this flow's end; the sweep must NOT emit plugin.configflow.expired");
    }


    [Fact]
    public async Task Three_flows_past_their_deadline_emit_three_independent_audit_entries_in_one_pass()
    {
        var userId = await CreateAdminUserAsync("probe-multi-expire");
        var client = factory.CreateClient();

        var flowId1 = await StartFlowAsync(client);
        var flowId2 = await StartFlowAsync(client);
        var flowId3 = await StartFlowAsync(client);

        using var scope = factory.Services.CreateScope();
        var reconciler = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);

        await reconciler.ReconcileAsync(CancellationToken.None);
        (await CountExpiredAuditsAsync(userId, flowId1)).Should().Be(0);
        (await CountExpiredAuditsAsync(userId, flowId2)).Should().Be(0);
        (await CountExpiredAuditsAsync(userId, flowId3)).Should().Be(0);

        await MakeDueAsync(scope.ServiceProvider, flowId1, flowId2, flowId3);
        await reconciler.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userId, flowId1))
            .Should().Be(1, "flow 1 must emit exactly one plugin.configflow.expired audit");
        (await CountExpiredAuditsAsync(userId, flowId2))
            .Should().Be(1, "flow 2 must emit exactly one plugin.configflow.expired audit");
        (await CountExpiredAuditsAsync(userId, flowId3))
            .Should().Be(1, "flow 3 must emit exactly one plugin.configflow.expired audit");
    }


    [Fact]
    public async Task Expired_flow_for_userA_does_not_emit_audit_for_userB()
    {
        var userAId = await CreateAdminUserAsync("probe-cross-user-a");
        var client = factory.CreateClient();
        var flowId = await StartFlowAsync(client);

        var userBId = await factory.CreateUserAsync("probe-cross-user-b", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        using var scope = factory.Services.CreateScope();
        var reconciler = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);

        await reconciler.ReconcileAsync(CancellationToken.None);
        await MakeDueAsync(scope.ServiceProvider, flowId);
        await reconciler.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userAId, flowId))
            .Should().Be(1, "user A's expired flow must produce an audit");

        using var scope2 = factory.Services.CreateScope();
        var db = scope2.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var userBExpiredAudits = await db.AuditEntries
            .AsNoTracking()
            .CountAsync(e => e.UserId == userBId && e.EventType == "plugin.configflow.expired");
        userBExpiredAudits.Should().Be(0,
            "user B has no flows; user A's expiry must not be audited to them");
    }

    [Fact]
    public async Task Fresh_reconciler_instance_ends_the_flows_the_previous_one_left_due()
    {
        var userId = await CreateAdminUserAsync("probe-restart-sweep");
        var client = factory.CreateClient();

        var flowId1 = await StartFlowAsync(client);
        var flowId2 = await StartFlowAsync(client);

        using var scope = factory.Services.CreateScope();
        var reconciler1 = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);
        await reconciler1.ReconcileAsync(CancellationToken.None);
        await MakeDueAsync(scope.ServiceProvider, flowId1, flowId2);

        var reconciler2 = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);
        await reconciler2.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userId, flowId1)).Should().Be(1, "a restarted sweeper needs no previous scan");
        (await CountExpiredAuditsAsync(userId, flowId2)).Should().Be(1, "a restarted sweeper needs no previous scan");
    }


    [Fact]
    public async Task Submit_to_gone_flow_returns_410_with_problem_json_content_type_and_errorCode()
    {
        await CreateAdminUserAsync("probe-body-shape");
        var client = factory.CreateClient();

        var flowId = await StartFlowAsync(client);

        var abortResp = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var submitResp = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?>()));

        submitResp.StatusCode.Should().Be(HttpStatusCode.Gone,
            "submitting to an aborted flow must return 410 Gone");

        submitResp.Content.Headers.ContentType?.MediaType
            .Should().Be("application/problem+json",
                "410 responses must carry the RFC 9457 problem media type");

        var raw = await submitResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        doc.RootElement.TryGetProperty("errorCode", out var codeElement)
            .Should().BeTrue("ProblemDetails extensions must include the 'errorCode' field");
        codeElement.GetString().Should().Be(
            ConfigFlowErrorCodes.ConfigFlowExpired,
            "the errorCode must be the stable machine-readable constant CONFIG_FLOW_EXPIRED");
    }

    [Fact]
    public async Task A_flow_whose_end_was_claimed_but_never_deleted_is_cleaned_up_without_an_expired_audit()
    {
        var userId = await CreateAdminUserAsync("probe-claimed-leftover");
        var client = factory.CreateClient();
        var flowId = await StartFlowAsync(client);

        using var scope = factory.Services.CreateScope();
        var redisDb = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        await redisDb.StringSetAsync(ConfigFlowOrchestrator.TombstoneKey(flowId), "other-replica", new ConfigFlowOptions().EndClaimTtl());
        await MakeDueAsync(scope.ServiceProvider, flowId);
        var reconciler = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);

        await reconciler.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userId, flowId)).Should().Be(0, "another end claimed the flow, so it is not an expiry");
        (await redisDb.KeyExistsAsync(RedisConfigFlowStore.FlowKey(flowId))).Should().BeFalse("the leftover state goes");
    }
}
