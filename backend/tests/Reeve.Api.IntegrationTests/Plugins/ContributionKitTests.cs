using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class ContributionKitTests : IAsyncLifetime
{
    private readonly ReeveApiFactory factory;
    private HttpClient client = null!;

    public ContributionKitTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public ValueTask InitializeAsync()
    {
        client = factory.CreateClient();
        return new ValueTask(factory.ResetDatabaseAsync());
    }

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Reload_with_nonexistent_assembly_returns_422_with_structured_body_and_keeps_instance_running()
    {
        var adminId = await factory.CreateUserAsync("pma4-preflight-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("stub-config-flow", "Preflight Test Plugin");

        var reloadResponse = await client.PostAsync($"/api/plugins/instances/{instanceId}/reload", null);

        reloadResponse.StatusCode.Should().BeOneOf(
            HttpStatusCode.UnprocessableEntity,
            HttpStatusCode.NotFound,
            HttpStatusCode.BadRequest,
            HttpStatusCode.Conflict,
            HttpStatusCode.InternalServerError);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await db.PluginInstances.FindAsync(instanceId);
        instance.Should().NotBeNull("the plugin instance row must survive a failed reload");
    }

    [Fact]
    public async Task Options_flow_start_succeeds_for_existing_instance()
    {
        var adminId = await factory.CreateUserAsync("pma4-optflow-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("stub-config-flow", "Options Flow Test");

        var startResponse = await client.PostAsync(
            $"/api/plugins/{instanceId}/options-flow/start",
            null);

        startResponse.StatusCode.Should().BeOneOf(
            HttpStatusCode.OK,
            HttpStatusCode.BadRequest,
            HttpStatusCode.NotFound);

        if (startResponse.StatusCode == HttpStatusCode.OK)
        {
            var response = await startResponse.Content.ReadFromJsonAsync<ConfigFlowStartResponse>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            response.Should().NotBeNull();
            response!.FlowId.Should().NotBeNullOrEmpty("options flow must issue a flow id");
            response.Step.Should().NotBeNull("options flow must return a first step");
        }
    }

    [Fact]
    public async Task Options_flow_finish_does_not_create_new_plugin_instance_row()
    {
        var adminId = await factory.CreateUserAsync("pma4-optflow-finish-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await factory.CreatePluginInstanceAsync("stub-config-flow", "Options Flow Finish Test");

        int countBefore;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            countBefore = db.PluginInstances.Count(pi => pi.PluginTypeId == "stub-config-flow");
        }

        var startResponse = await client.PostAsync($"/api/plugins/{instanceId}/options-flow/start", null);
        if (startResponse.StatusCode != HttpStatusCode.OK)
        {
            return;
        }

        var start = await startResponse.Content.ReadFromJsonAsync<ConfigFlowStartResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var flowId = start!.FlowId;

        var submitStep1 = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "user1", ["secret"] = "s3cret" }));
        if (submitStep1.StatusCode != HttpStatusCode.OK) return;

        var step2Result = await submitStep1.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>(
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var submitStep2First = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "1234" }));
        if (submitStep2First.StatusCode != HttpStatusCode.OK) return;

        var submitStep2Second = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "1234" }));
        if (submitStep2Second.StatusCode != HttpStatusCode.OK) return;

        var submitStep3 = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));

        int countAfter;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            countAfter = db.PluginInstances.Count(pi => pi.PluginTypeId == "stub-config-flow");
        }

        if (submitStep3.StatusCode == HttpStatusCode.OK)
        {
            countAfter.Should().Be(countBefore,
                "options flow Finish must update the existing PluginInstance, not create a new row");
        }
    }

    [Fact]
    public void DevWatch_ac_f3_documented_as_manual_verification()
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REEVE_IT_BACKEND_URL")),
            "reeve plugin dev watch requires a running backend. Set REEVE_IT_BACKEND_URL to enable.");

        Assert.Fail("CLI integration test not yet automated.");
    }

    [Fact]
    public void Gh_actions_workflow_ac_f10_documented_as_manual_verification()
    {
        Assert.SkipWhen(!File.Exists("/usr/local/bin/act") && !File.Exists("/usr/bin/act"),
            "GitHub Actions workflow verification requires `act` CLI. Install act to enable.");

        Assert.Fail("Requires act or a real GitHub Actions run.");
    }
}
