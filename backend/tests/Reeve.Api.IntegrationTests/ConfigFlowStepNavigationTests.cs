using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class ConfigFlowStepNavigationTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public ConfigFlowStepNavigationTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> CreateAdminAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = id;
        return id;
    }

    private Task<HttpResponseMessage> StartFlowAsync(string pluginTypeId)
        => client.PostAsJsonAsync("/api/plugins/config-flow/start", new { pluginTypeId });

    private Task<HttpResponseMessage> SubmitAsync(string flowId, string stepId, object? answers = null)
    {
        var dict = answers is null
            ? new Dictionary<string, object?>()
            : JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(answers))!;
        return client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest(stepId, dict));
    }

    [Fact]
    public async Task HistoryRewind_drops_step2_and_step3_answers_after_back_to_step1()
    {
        await CreateAdminAsync("probe-1-admin");

        var startResp = await StartFlowAsync("stub-config-flow-3step-allowback");
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        startBody!.Step.Id.Should().Be("step1");
        var flowId = startBody.FlowId;

        var r1 = await SubmitAsync(flowId, "step1", new { username = "alice" });
        r1.StatusCode.Should().Be(HttpStatusCode.OK);
        var b1 = await r1.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        b1!.Step!.Id.Should().Be("step2");

        var r2 = await SubmitAsync(flowId, "step2", new { code = "123" });
        r2.StatusCode.Should().Be(HttpStatusCode.OK);
        var b2 = await r2.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        b2!.Step!.Id.Should().Be("step3");
        b2.Step.AllowBack.Should().BeTrue("step3 must declare AllowBack=true so back-nav is possible");

        var backResp = await SubmitAsync(flowId, "step1", new { username = "bob" });
        backResp.StatusCode.Should().Be(HttpStatusCode.OK, "back-nav must succeed when current step (step3) has AllowBack=true");
        var backBody = await backResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        backBody!.Step!.Id.Should().Be("step2", "the plugin's step1 handler should emit step2 again after back-nav");

        using var scope = factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IConfigFlowStore>();
        var state = await store.GetAsync(flowId, CancellationToken.None);
        state.Should().NotBeNull("flow must still be alive after back-nav");

        state!.StepAnswers.Should().NotContainKey("step3",
            "step3 answers must be pruned when the user rewinds past step3");
        state.StepAnswers.Should().NotContainKey("step2",
            "step2 answers must be pruned when the user rewinds past step2");

        state.StepAnswers.Should().ContainKey("step1",
            "step1 answers from the re-invocation should be saved after the plugin returned NextStep");
        state.StepAnswers["step1"].Should().ContainKey("username");

        state.StepHistory.Should().NotBeNull();
        state.StepHistory!.Select(e => e.StepId).Should().NotContain("step3",
            "step3 must be pruned from StepHistory after the rewind");
    }

    [Fact]
    public async Task BackNav_checks_only_leaving_step_NOT_intermediate_steps()
    {
        await CreateAdminAsync("probe-2-admin");

        var startResp = await StartFlowAsync("stub-config-flow-3step-allowback");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var r1 = await SubmitAsync(flowId, "step1", new { username = "alice" });
        r1.StatusCode.Should().Be(HttpStatusCode.OK);
        var r2 = await SubmitAsync(flowId, "step2", new { code = "xyz" });
        r2.StatusCode.Should().Be(HttpStatusCode.OK);

        var backToStep1 = await SubmitAsync(flowId, "step1", new { username = "bob" });
        backToStep1.StatusCode.Should().Be(HttpStatusCode.OK,
            "direct back-nav from step3 (AllowBack=true) to step1 must be accepted; " +
            "the implementation does not check intermediate steps' AllowBack flags");

        var backBody = await backToStep1.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        backBody!.Step!.Id.Should().Be("step2",
            "after back-nav to step1, the plugin re-emits step2 as the next step");

        var startResp2 = await StartFlowAsync("stub-config-flow");
        var flowId2 = (await startResp2.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;
        await SubmitAsync(flowId2, "step1", new { username = "x", secret = "y" });
        var rejectedBack = await SubmitAsync(flowId2, "step1", new { username = "x", secret = "y" });
        rejectedBack.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "back-nav is rejected when the currently-left step (step2) has AllowBack=false");
        var rawJson = await rejectedBack.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(rawJson);
        doc.RootElement.TryGetProperty("errorCode", out var ecProp).Should().BeTrue();
        ecProp.GetString().Should().Be("INVALID_STEP_NAVIGATION");
        doc.RootElement.TryGetProperty("stepId", out var sidProp).Should().BeTrue();
        sidProp.GetString().Should().Be("step1");
    }

    [Fact]
    public async Task ErrorCode_body_shape_is_correct_strict_JSON()
    {
        await CreateAdminAsync("probe-3-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        await SubmitAsync(flowId, "step1", new { username = "x", secret = "y" });

        const string targetStep = "step1";
        var resp = await SubmitAsync(flowId, targetStep, new { username = "x", secret = "y" });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        resp.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json",
            "the response must use the Problem Details media type");

        var rawJson = await resp.Content.ReadAsStringAsync();
        rawJson.Should().NotBeNullOrEmpty();

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        root.TryGetProperty("status", out var statusProp).Should().BeTrue("ProblemDetails must include 'status'");
        statusProp.GetInt32().Should().Be(400);

        root.TryGetProperty("errorCode", out var ecProp).Should().BeTrue(
            "errorCode must be a top-level property (serialised from ProblemDetails.Extensions)");
        ecProp.ValueKind.Should().Be(JsonValueKind.String, "errorCode must be a JSON string");
        ecProp.GetString().Should().Be("INVALID_STEP_NAVIGATION",
            "must exactly match ConfigFlowBackNotAllowedException.ErrorCode constant");

        root.TryGetProperty("stepId", out var sidProp).Should().BeTrue(
            "stepId must be a top-level property (serialised from ProblemDetails.Extensions)");
        sidProp.ValueKind.Should().Be(JsonValueKind.String, "stepId must be a JSON string");
        sidProp.GetString().Should().Be(targetStep,
            "stepId must echo exactly the stepId the client submitted that triggered the rejection");

        root.TryGetProperty("extensions", out _).Should().BeFalse(
            "ProblemDetails.Extensions must be serialised as flat root properties, not under an 'extensions' key");
    }

    [Fact]
    public async Task SubmitCurrentStepTwice_second_submit_is_accepted()
    {
        await CreateAdminAsync("probe-4-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        await SubmitAsync(flowId, "step1", new { username = "alice", secret = "s" });

        var step2First = await SubmitAsync(flowId, "step2", new { code = "wrong" });
        step2First.StatusCode.Should().Be(HttpStatusCode.OK,
            "first submit of current step2 must be accepted");
        var step2FirstBody = await step2First.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        step2FirstBody!.Retry.Should().BeTrue("first step2 call returns Retry per stub-config-flow logic");

        var step2Second = await SubmitAsync(flowId, "step2", new { code = "correct" });
        step2Second.StatusCode.Should().Be(HttpStatusCode.OK,
            "second submit of current step2 must be accepted (still the current step)");
        var step2SecondBody = await step2Second.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        step2SecondBody!.Step!.Id.Should().Be("step3",
            "second step2 call should advance the flow to step3");
    }

    [Fact]
    public async Task ForwardSkip_to_unreached_step_is_rejected()
    {
        await CreateAdminAsync("probe-5-admin");

        var startResp = await StartFlowAsync("stub-config-flow-3step-allowback");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var skipResp = await SubmitAsync(flowId, "step2", new { code = "skip" });
        skipResp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "forward skip to an unreached step must be rejected");

        using var doc = JsonDocument.Parse(await skipResp.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("errorCode", out var ec).Should().BeTrue();
        ec.GetString().Should().Be("INVALID_STEP_NAVIGATION");
        doc.RootElement.TryGetProperty("stepId", out var sid).Should().BeTrue();
        sid.GetString().Should().Be("step2");

        var skipResp3 = await SubmitAsync(flowId, "step3", new { confirm = "skip3" });
        skipResp3.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "forward skip to a further unreached step must also be rejected");
        using var doc3 = JsonDocument.Parse(await skipResp3.Content.ReadAsStringAsync());
        doc3.RootElement.TryGetProperty("stepId", out var sid3).Should().BeTrue();
        sid3.GetString().Should().Be("step3");

        var continueResp = await SubmitAsync(flowId, "step1", new { username = "alice" });
        continueResp.StatusCode.Should().Be(HttpStatusCode.OK,
            "the flow must still accept the correct current-step submission after forward-skip rejections");
        var continueBody = await continueResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        continueBody!.Step!.Id.Should().Be("step2", "submitting the correct step1 must advance to step2");
    }

    [Fact]
    public async Task BrokenPatch_probe_documentation_marker()
    {
        await CreateAdminAsync("probe-6-admin");

        var startResp = await StartFlowAsync("stub-config-flow");
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        await SubmitAsync(flowId, "step1", new { username = "guard-probe", secret = "s" });

        var resp = await SubmitAsync(flowId, "step1", new { username = "guard-probe", secret = "s" });
        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "EnforceStepNavigation guard must be active; back-nav returns 400");
    }
}
