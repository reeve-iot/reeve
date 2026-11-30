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
using StackExchange.Redis;

namespace Reeve.Api.IntegrationTests.Plugins;

[Collection("IntegrationTests")]
public sealed class DiscordWebhookConfigFlowTests
{
    private const string DiscordPluginTypeId = "discord-webhook";
    private const string SentinelWebhookUrl = "https://discord.com/api/webhooks/999888777666/TESTSECRET_discord_xyz";

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public DiscordWebhookConfigFlowTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        this.client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    private async Task<Guid> AuthAsAdminAsync(string name)
    {
        var id = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = id;
        return id;
    }

    [Fact]
    public async Task Discord_plugin_reports_supportsConfigFlow_true()
    {
        await AuthAsAdminAsync("discord-admin-a");

        var response = await client.GetAsync("/api/plugins/types");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var types = await response.Content.ReadFromJsonAsync<IReadOnlyCollection<PluginTypeResponse>>();
        types.Should().NotBeNull();

        var discord = types!.FirstOrDefault(t => t.PluginTypeId == DiscordPluginTypeId);
        discord.Should().NotBeNull("discord-webhook must be registered in the test registry");
        discord!.SupportsConfigFlow.Should().BeTrue(
            "Discord plugin implements IConfigFlowFactory with a non-null StartStep");
    }

    [Fact]
    public async Task Discord_config_flow_completes_and_webhookUrl_is_encrypted_in_Redis()
    {
        await AuthAsAdminAsync("discord-admin-b");

        factory.DiscordWebhookHttpResponder = (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new { pluginTypeId = DiscordPluginTypeId });
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var startBody = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        startBody.Should().NotBeNull();
        var flowId = startBody!.FlowId;
        startBody.Step.Id.Should().Be("step-info");

        var submit1 = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-info", new Dictionary<string, object?>()));
        submit1.StatusCode.Should().Be(HttpStatusCode.OK);
        var body1 = await submit1.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body1!.Step.Should().NotBeNull();
        body1.Step!.Id.Should().Be("step-form");
        body1.Step.Fields.Should().NotBeNullOrEmpty();
        body1.Step.Fields!.Should().Contain(f => f.Name == "WebhookUrl",
            "form step must contain the WebhookUrl field");

        var submit2 = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-form", new Dictionary<string, object?>
            {
                ["WebhookUrl"] = SentinelWebhookUrl,
                ["DisplayName"] = "Test Bot",
            }));
        submit2.StatusCode.Should().Be(HttpStatusCode.OK);
        var body2 = await submit2.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body2!.Step.Should().NotBeNull();
        body2.Step!.Id.Should().Be("step-validate");
        body2.Step.Mode.Should().Be("Validate",
            "step-form must advance to a Validate-mode step so the client auto-submits the probe");

        await AssertSentinelAbsentFromRedisAsync(flowId, SentinelWebhookUrl,
            "after step-form submit (WebhookUrl is Sensitive=true and must be encrypted)");

        var submit3 = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-validate", new Dictionary<string, object?>()));
        submit3.StatusCode.Should().Be(HttpStatusCode.OK);
        var body3 = await submit3.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body3!.Done.Should().BeTrue("validation step should complete the flow");
        body3.PluginInstanceId.Should().NotBeNull();

        var instanceId = body3.PluginInstanceId!.Value;
        await AssertWebhookUrlEncryptedInDbAsync(instanceId);
    }

    [Fact]
    public async Task Discord_validate_step_retries_with_discord_error_on_401()
    {
        await AuthAsAdminAsync("discord-admin-c");

        const string discordErrorMessage = "401: Unauthorized";
        factory.DiscordWebhookHttpResponder = (_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { message = discordErrorMessage }),
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
            return Task.FromResult(resp);
        };

        var flowId = await StartFlowAndReachValidateStepAsync();

        var submit = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-validate", new Dictionary<string, object?>()));
        submit.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await submit.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();

        body!.Done.Should().BeFalse("401 from Discord should produce a Retry, not Finish");
        body.Message.Should().NotBeNullOrEmpty();
        body.Message.Should().Contain("401");
        body.Message.Should().Contain(discordErrorMessage,
            "the Discord error 'message' field must be surfaced verbatim");
    }

    [Fact]
    public async Task Discord_form_step_retries_on_non_discord_url()
    {
        await AuthAsAdminAsync("form-val-admin");

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new { pluginTypeId = DiscordPluginTypeId });
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-info", new Dictionary<string, object?>()));

        var submit = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-form", new Dictionary<string, object?>
            {
                ["WebhookUrl"] = "https://evil.example/api/webhooks/123/abc",
            }));
        submit.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await submit.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body!.Done.Should().BeFalse();
        body.Message.Should().Contain("Discord webhook URL");
    }

    private async Task<string> StartFlowAndReachValidateStepAsync()
    {
        factory.DiscordWebhookHttpResponder ??= (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new { pluginTypeId = DiscordPluginTypeId });
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-info", new Dictionary<string, object?>()));

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step-form", new Dictionary<string, object?>
            {
                ["WebhookUrl"] = SentinelWebhookUrl,
                ["DisplayName"] = "Test Bot",
            }));

        return flowId;
    }

    private async Task AssertSentinelAbsentFromRedisAsync(string flowId, string sentinel, string context)
    {
        using var scope = factory.Services.CreateScope();
        var redis = scope.ServiceProvider.GetRequiredService<IConnectionMultiplexer>();
        var db = redis.GetDatabase();
        var key = RedisConfigFlowStore.FlowKey(flowId);
        var raw = await db.StringGetAsync(key);

        raw.HasValue.Should().BeTrue(
            $"flow-state key must exist while flow is in-progress ({context})");
        var asUtf8 = System.Text.Encoding.UTF8.GetString((byte[])raw!);

        asUtf8.Should().NotContain(sentinel,
            $"sensitive WebhookUrl must not appear in plaintext in Redis flow-state ({context})");
    }

    private async Task AssertWebhookUrlEncryptedInDbAsync(Guid instanceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var row = await db.IntegrationSettings
            .AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == instanceId.ToString("N") && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(SentinelWebhookUrl,
            "WebhookUrl is Sensitive=true and must be encrypted at rest in integration_settings");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.TryGetProperty("WebhookUrl", out var urlEl).Should().BeTrue();
        urlEl.GetString().Should().NotBeNull().And.StartWith("enc:",
            "the encrypted WebhookUrl must use the enc: ciphertext prefix");
    }
}
