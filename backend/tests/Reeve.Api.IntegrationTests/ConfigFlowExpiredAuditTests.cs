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
public sealed class ConfigFlowExpiredAuditTests
{
    private readonly ReeveApiFactory factory;

    public ConfigFlowExpiredAuditTests(ReeveApiFactory factory)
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

    [Fact]
    public async Task Submit_after_abort_returns_410_with_CONFIG_FLOW_EXPIRED_error_code()
    {
        await CreateAdminUserAsync("submit-admin");
        var client = factory.CreateClient();

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        var abortResp = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var submitResp = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.Gone);

        var raw = await submitResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        var hasErrorCode = doc.RootElement.TryGetProperty("errorCode", out var codeProp);
        hasErrorCode.Should().BeTrue("the 410 ProblemDetails must surface the structured error code");
        codeProp.GetString().Should().Be("CONFIG_FLOW_EXPIRED",
            "the frontend dispatches on the stable code, not the human-readable message");
    }

    [Fact]
    public async Task Abort_after_abort_returns_410_with_CONFIG_FLOW_EXPIRED_error_code()
    {
        await CreateAdminUserAsync("abort-admin");
        var client = factory.CreateClient();

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        var secondAbort = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        secondAbort.StatusCode.Should().Be(HttpStatusCode.Gone);

        var raw = await secondAbort.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        doc.RootElement.TryGetProperty("errorCode", out var codeProp).Should().BeTrue();
        codeProp.GetString().Should().Be("CONFIG_FLOW_EXPIRED");
    }

    private static async Task MakeDueAsync(IServiceProvider services, string flowId)
    {
        var clock = services.GetRequiredService<Reeve.Application.Abstractions.ISystemClock>();
        var redisDb = services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        await redisDb.SortedSetAddAsync(
            RedisConfigFlowStore.DeadlinesKey, flowId, clock.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds());
    }

    [Fact]
    public async Task A_flow_past_its_deadline_emits_plugin_configflow_expired_audit_once()
    {
        var userId = await CreateAdminUserAsync("audit-admin");
        var client = factory.CreateClient();

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        using var scope = factory.Services.CreateScope();
        var reconciler = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);

        await reconciler.ReconcileAsync(CancellationToken.None);
        (await CountExpiredAuditsAsync(userId, flowId)).Should().Be(0, "no expired audit should fire while the flow is not yet due");

        await MakeDueAsync(scope.ServiceProvider, flowId);
        await reconciler.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userId, flowId)).Should().Be(1, "the sweep must emit plugin.configflow.expired exactly once for the due flow");
        var redisDb = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        (await redisDb.KeyExistsAsync(RedisConfigFlowStore.FlowKey(flowId))).Should().BeFalse("the end deletes the state");

        await reconciler.ReconcileAsync(CancellationToken.None);
        (await CountExpiredAuditsAsync(userId, flowId)).Should().Be(1, "the audit must be idempotent across subsequent passes");
    }

    [Fact]
    public async Task Abort_claims_the_end_so_the_sweep_does_not_emit_expired_audit()
    {
        var userId = await CreateAdminUserAsync("tombstone-admin");
        var client = factory.CreateClient();

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest("stub-config-flow"));
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        using var scope = factory.Services.CreateScope();
        var reconciler = ActivatorUtilities.CreateInstance<ConfigFlowReconciliationJob>(scope.ServiceProvider);

        var abortResp = await client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var redisDb = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        (await redisDb.KeyExistsAsync(ConfigFlowOrchestrator.TombstoneKey(flowId)))
            .Should().BeTrue("the abort must take the end claim");

        await MakeDueAsync(scope.ServiceProvider, flowId);
        await reconciler.ReconcileAsync(CancellationToken.None);

        (await CountExpiredAuditsAsync(userId, flowId)).Should().Be(0, "the abort decided this flow's end");
        (await redisDb.SortedSetScoreAsync(RedisConfigFlowStore.DeadlinesKey, flowId)).Should().BeNull("the sweep drops the entry of an ended flow");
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
}
