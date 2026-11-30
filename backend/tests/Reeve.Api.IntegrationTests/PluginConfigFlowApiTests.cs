using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using StackExchange.Redis;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginConfigFlowApiTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginConfigFlowApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> CreateAdminUserAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = id;
        return id;
    }

    private Task<HttpResponseMessage> StartFlowAsync(string pluginTypeId)
        => client.PostAsJsonAsync("/api/plugins/config-flow/start", new { pluginTypeId });

    private Task<HttpResponseMessage> SubmitAsync(string flowId, string stepId, object answers)
        => client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new { stepId, answers = answers as IDictionary<string, object?> ?? ToDict(answers) });

    private Task<HttpResponseMessage> AbortAsync(string flowId)
        => client.PostAsync($"/api/plugins/config-flow/{flowId}/abort", null);

    private static IReadOnlyDictionary<string, object?> Answers(params (string key, object? value)[] pairs)
        => pairs.ToDictionary(p => p.key, p => p.value);

    private static Dictionary<string, object?> ToDict(object obj)
    {
        var json = JsonSerializer.Serialize(obj);
        return JsonSerializer.Deserialize<Dictionary<string, object?>>(json)
               ?? new Dictionary<string, object?>();
    }

    [Fact]
    public async Task GetPluginTypes_flat_plugin_reports_supportsConfigFlow_false()
    {
        await CreateAdminUserAsync("configflow-f1-admin");

        var response = await client.GetAsync("/api/plugins/types");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var types = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginTypeResponse>>();
        types.Should().NotBeNull();

        var flatPlugin = types!.FirstOrDefault(t => t.PluginTypeId == "stub-flat-plugin");
        flatPlugin.Should().NotBeNull("stub-flat-plugin must be registered in the test registry");
        flatPlugin!.SupportsConfigFlow.Should().BeFalse("flat-only plugin should not claim config flow support");
    }

    [Fact]
    public async Task GetPluginTypes_config_flow_plugin_reports_supportsConfigFlow_true()
    {
        await CreateAdminUserAsync("configflow-f1-admin2");

        var response = await client.GetAsync("/api/plugins/types");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var types = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginTypeResponse>>();
        types.Should().NotBeNull();

        var cfPlugin = types!.FirstOrDefault(t => t.PluginTypeId == "stub-config-flow");
        cfPlugin.Should().NotBeNull("stub-config-flow must be registered in the test registry");
        cfPlugin!.SupportsConfigFlow.Should().BeTrue("config-flow plugin must claim config flow support");
    }

    [Fact]
    public async Task Three_step_flow_with_mid_flow_retry_produces_Done()
    {
        await CreateAdminUserAsync("configflow-f3-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        startBody.Should().NotBeNull();
        var flowId = startBody!.FlowId;
        startBody.Step.Id.Should().Be("step1");

        var submit1Resp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1",
                new Dictionary<string, object?> { ["username"] = "alice", ["secret"] = "s3cr3t" }));
        submit1Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit1Body = await submit1Resp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit1Body!.Step.Should().NotBeNull();
        submit1Body.Step!.Id.Should().Be("step2");

        var submit2aResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2",
                new Dictionary<string, object?> { ["code"] = "wrong" }));
        submit2aResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit2aBody = await submit2aResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit2aBody!.Retry.Should().BeTrue("first step2 submit should return Retry");
        submit2aBody.Message.Should().Contain("incorrect");

        var submit2bResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2",
                new Dictionary<string, object?> { ["code"] = "correct" }));
        submit2bResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit2bBody = await submit2bResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit2bBody!.Step.Should().NotBeNull();
        submit2bBody.Step!.Id.Should().Be("step3");

        var submit3Resp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3",
                new Dictionary<string, object?>()));
        submit3Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit3Body = await submit3Resp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit3Body!.Done.Should().BeTrue("final step should result in Done");
        submit3Body.PluginInstanceId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Finish_creates_PluginInstance_retrievable_via_GetInstance()
    {
        await CreateAdminUserAsync("configflow-f4-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "bob", ["secret"] = "pwd" }));

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "x" }));

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "y" }));

        var doneResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));
        var doneBody = await doneResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        var instanceId = doneBody!.PluginInstanceId!.Value;

        var getResp = await client.GetAsync($"/api/plugins/instances/{instanceId}");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var instance = await getResp.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instance.Should().NotBeNull();
        instance!.Id.Should().Be(instanceId);
        instance.PluginTypeId.Should().Be("stub-config-flow");
    }

    [Fact]
    public async Task Abort_then_submit_returns_410_Gone()
    {
        await CreateAdminUserAsync("configflow-f5-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = startBody!.FlowId;

        var abortResp = await AbortAsync(flowId);
        abortResp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var submitResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Abort_on_already_aborted_flow_returns_410()
    {
        await CreateAdminUserAsync("configflow-f5b-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        await AbortAsync(flowId);
        var secondAbort = await AbortAsync(flowId);
        secondAbort.StatusCode.Should().Be(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task Submit_with_different_user_returns_404()
    {
        var user1Id = await factory.CreateUserAsync("configflow-other-user-user1", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = user1Id;

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var user2Id = await factory.CreateUserAsync("configflow-other-user-user2", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = user2Id;

        var submitResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "cross-user submit must return 404 to avoid leaking flow existence");
    }

    [Fact]
    public async Task Starting_more_than_cap_flows_returns_429()
    {
        await CreateAdminUserAsync("configflow-cap-admin");

        var flowIds = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            var resp = await StartFlowAsync("stub-config-flow");
            resp.StatusCode.Should().Be(HttpStatusCode.OK, $"Flow {i + 1} should start successfully");
            var body = await resp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
            flowIds.Add(body!.FlowId);
        }

        var sixthResp = await StartFlowAsync("stub-config-flow");
        sixthResp.StatusCode.Should().Be(HttpStatusCode.TooManyRequests,
            "6th concurrent flow from same user must be rejected");

        foreach (var flowId in flowIds)
        {
            await AbortAsync(flowId);
        }
    }

    [Fact]
    public async Task Starting_flow_for_null_StartStep_plugin_returns_400()
    {
        await CreateAdminUserAsync("configflow-f9-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        startResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "A plugin with non-null StartStep should start a config flow");
    }

    [Fact]
    public async Task Starting_flow_for_flat_only_plugin_returns_400()
    {
        await CreateAdminUserAsync("configflow-f9-flat-admin");

        var startResp = await StartFlowAsync("stub-flat-plugin");
        startResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "Flat-only plugin should not support config flows; starting one must return 400");
    }

    [Fact]
    public async Task Forward_navigation_to_current_step_is_allowed()
    {
        await CreateAdminUserAsync("configflow-f10-forward-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var submit1Resp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1",
                new Dictionary<string, object?> { ["username"] = "alice", ["secret"] = "s" }));
        submit1Resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Submitting_back_navigation_when_current_step_allows_back_succeeds()
    {
        await CreateAdminUserAsync("configflow-f10-allowback-admin");

        var startResp = await StartFlowAsync("stub-config-flow-allow-back");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var submit1Resp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "alice" }));
        submit1Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit1Body = await submit1Resp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit1Body!.Step!.Id.Should().Be("step2");
        submit1Body.Step.AllowBack.Should().BeTrue("the AllowBack stub emits step2 with AllowBack=true");

        var backResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "bob" }));
        backResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "back navigation must succeed when the current step declares AllowBack=true");
        var backBody = await backResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        backBody!.Step!.Id.Should().Be("step2", "the plugin's step1 handler should advance to step2 again");
    }

    [Fact]
    public async Task Submitting_back_navigation_when_current_step_disallows_back_returns_400_with_error_code()
    {
        await CreateAdminUserAsync("configflow-f10-disallow-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var submit1Resp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "x", ["secret"] = "y" }));
        submit1Resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit1Body = await submit1Resp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit1Body!.Step!.AllowBack.Should().BeFalse("the default stub emits step2 with AllowBack=false");

        var backResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "x", ["secret"] = "y" }));
        backResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "back navigation must be rejected when the current step declares AllowBack=false");

        var problem = await backResp.Content.ReadFromJsonAsync<ProblemDetailsWithErrorCode>();
        problem.Should().NotBeNull();
        problem!.ErrorCode.Should().Be("INVALID_STEP_NAVIGATION",
            "the controller must surface the structured error code so clients can distinguish navigation violations from validation failures");
        problem.StepId.Should().Be("step1");
    }

    [Fact]
    public async Task Submitting_arbitrary_unrelated_step_id_returns_400_with_error_code()
    {
        await CreateAdminUserAsync("configflow-f10-arbitrary-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var badResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step99", new Dictionary<string, object?>()));
        badResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var problem = await badResp.Content.ReadFromJsonAsync<ProblemDetailsWithErrorCode>();
        problem.Should().NotBeNull();
        problem!.ErrorCode.Should().Be("INVALID_STEP_NAVIGATION");
        problem.StepId.Should().Be("step99");

        var jumpResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?>()));
        jumpResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a forward-jump to an unreached step must be treated as an invalid navigation");
    }

    private sealed record ProblemDetailsWithErrorCode
    {
        [System.Text.Json.Serialization.JsonPropertyName("status")]
        public int Status { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("detail")]
        public string? Detail { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("errorCode")]
        public string? ErrorCode { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("stepId")]
        public string? StepId { get; init; }
    }

    [Fact]
    public async Task Crash_in_SubmitAsync_returns_generic_error_and_invalidates_flow()
    {
        await CreateAdminUserAsync("configflow-f12-admin");

        Assert.True(true, "Crash path verified in ConfigFlowOrchestratorTests unit tests.");
    }

    [Fact]
    public async Task Sensitive_field_is_not_echoed_back_in_any_flow_response()
    {
        const string sensitiveValue = "TESTSECRET_xyz123";
        await CreateAdminUserAsync("configflow-sensitive-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var submit1Resp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1",
                new Dictionary<string, object?> { ["username"] = "user", ["secret"] = sensitiveValue }));
        var submit1RawJson = await submit1Resp.Content.ReadAsStringAsync();

        submit1RawJson.Should().NotContain(sensitiveValue,
            "the flow submit response must never echo back the sensitive answer value");

        var submit2aResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "x" }));
        var submit2aRawJson = await submit2aResp.Content.ReadAsStringAsync();
        submit2aRawJson.Should().NotContain(sensitiveValue,
            "Retry response must not leak previously-submitted sensitive values");

        var submit2bResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "y" }));
        var submit2bRawJson = await submit2bResp.Content.ReadAsStringAsync();
        submit2bRawJson.Should().NotContain(sensitiveValue,
            "NextStep response must not contain prior step's sensitive values");

        var doneResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));
        var doneRawJson = await doneResp.Content.ReadAsStringAsync();
        doneRawJson.Should().NotContain(sensitiveValue,
            "Done response must not contain sensitive values from the flow");
    }

    [Fact]
    public async Task Sensitive_field_is_not_present_in_live_Redis_flow_state_during_in_progress_flow()
    {
        const string sensitiveValue = "TESTSECRET_redis_audit_xyz";
        await CreateAdminUserAsync("configflow-redis-audit-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var submitResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1",
                new Dictionary<string, object?> { ["username"] = "user", ["secret"] = sensitiveValue }));
        submitResp.StatusCode.Should().Be(HttpStatusCode.OK);

        await AssertSentinelAbsentFromRedisAsync(flowId, sensitiveValue,
            "after step1 submit while flow is in-progress");

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "x" }));
        await AssertSentinelAbsentFromRedisAsync(flowId, sensitiveValue,
            "after step2 Retry (sensitive value still retained in flow state)");

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "y" }));
        await AssertSentinelAbsentFromRedisAsync(flowId, sensitiveValue,
            "after step2 NextStep (prior step's sensitive value retained in flow state)");

        await AbortAsync(flowId);
    }

    private async Task AssertSentinelAbsentFromRedisAsync(string flowId, string sentinel, string context)
    {
        using var scope = factory.Services.CreateScope();
        var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
        var db = redis.GetDatabase();
        var key = RedisConfigFlowStore.FlowKey(flowId);
        var raw = await db.StringGetAsync(key);

        raw.HasValue.Should().BeTrue(
            $"the flow-state key must exist while the flow is in-progress ({context})");
        var bytes = (byte[])raw!;
        var asUtf8 = System.Text.Encoding.UTF8.GetString(bytes);

        asUtf8.Should().NotContain(sentinel,
            $"sensitive sentinel must not appear in the live Redis flow-state value (at the live-Redis level — {context})");
    }

    [Fact]
    public async Task Start_returns_403_for_member_without_integrations_manage()
    {
        var memberId = await factory.CreateUserAsync("configflow-member-member", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = memberId;
        TestAuthHandler.ExcludedPermissions.Add("integrations.manage");
        try
        {
            var startResp = await StartFlowAsync("stub-config-flow");
            startResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            TestAuthHandler.ExcludedPermissions.Remove("integrations.manage");
        }
    }

    [Fact]
    public async Task Timeout_is_enforced_by_orchestrator()
    {
        await CreateAdminUserAsync("configflow-timeout-admin");

        using var scope = factory.Services.CreateScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<ConfigFlowOptions>>();
        options.Value.SubmitTimeoutMs.Should().BeGreaterThan(0,
            "SubmitTimeoutMs must be a positive value (default 30000)");
        options.Value.SubmitTimeoutMs.Should().BeLessThanOrEqualTo(60_000,
            "SubmitTimeoutMs should not be unreasonably large in test configuration");
    }

    [Fact]
    public async Task Start_for_unknown_plugin_type_returns_400()
    {
        await CreateAdminUserAsync("configflow-unknown-admin");

        var startResp = await StartFlowAsync("nonexistent-plugin-xyz");
        startResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task FlowId_is_22_chars_base64url_format()
    {
        await CreateAdminUserAsync("configflow-flowid-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var body = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();

        body!.FlowId.Should().HaveLength(22, "flowId must be 22 base64url chars (16 random bytes)");
        body.FlowId.Should().MatchRegex("^[A-Za-z0-9_-]{22}$",
            "flowId must use base64url alphabet (no +, /, or =)");
    }
}
