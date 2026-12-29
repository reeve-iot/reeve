using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class FinishEncryptionEndToEndTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public FinishEncryptionEndToEndTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        this.client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task DbRow_contains_enc_prefix_and_no_plaintext_sentinel()
    {
        const string sensitiveSentinel = "PLAINTEXT_LEAK_PROBE_aabbcc";
        var adminId = await factory.CreateUserAsync("probe-1", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await DriveStubConfigFlowToFinishAsync(sensitiveSentinel, usernameValue: "alice-first");

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var integrationKey = instanceId.ToString("N");
        var row = await dbContext.IntegrationSettings
            .AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == integrationKey && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(sensitiveSentinel,
            "integration_settings.value_json must not leak the plaintext sensitive value");

        using var doc = JsonDocument.Parse(row.ValueJson);
        var secret = doc.RootElement.GetProperty("secret").GetString();
        secret.Should().NotBeNullOrEmpty();
        secret!.Should().StartWith("enc:",
            "the sensitive field's value must be persisted as enc: ciphertext");
        secret.Should().NotContain(sensitiveSentinel,
            "the ciphertext must not contain the plaintext substring");

        doc.RootElement.GetProperty("username").GetString().Should().Be("alice-first");

        var instance = await dbContext.PluginInstances
            .AsNoTracking()
            .SingleAsync(pi => pi.Id == instanceId);
        instance.SensitiveFieldNamesJson.Should().NotBeNullOrEmpty(
            "config-flow creates persist the sensitive-field set on the PluginInstance row");
        var persistedNames = JsonSerializer.Deserialize<string[]>(instance.SensitiveFieldNamesJson!)!;
        persistedNames.Should().BeEquivalentTo(["secret"]);
    }

    [Fact]
    public async Task GetInstance_masks_sensitive_field()
    {
        const string sensitiveSentinel = "MASK_PROBE_ddeeff";
        var adminId = await factory.CreateUserAsync("probe-2", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await DriveStubConfigFlowToFinishAsync(sensitiveSentinel, usernameValue: "alice-second");

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var rawBody = await response.Content.ReadAsStringAsync();
        rawBody.Should().NotContain(sensitiveSentinel,
            "the API response body must not contain the plaintext anywhere");

        var instance = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instance.Should().NotBeNull();
        instance!.Config.Should().ContainKey("secret");
        instance.Config.Should().ContainKey("secret").WhoseValue.Should().Be("***",
            "GET /api/plugins/instances/{id} must redact sensitive config-flow fields with ***");
        instance.Config.Should().ContainKey("username").WhoseValue.Should().Be("alice-second",
            "non-sensitive fields are passed through untouched");

        var listResp = await client.GetAsync("/api/plugins/instances");
        listResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var listBody = await listResp.Content.ReadAsStringAsync();
        listBody.Should().NotContain(sensitiveSentinel,
            "(list): the bulk GET endpoint must also mask sensitive config-flow fields");
    }

    [Fact]
    public async Task UpdateInstance_re_encrypts_sensitive_value_using_persisted_set()
    {
        const string createSentinel = "CREATE_PROBE_001122";
        const string updateSentinel = "UPDATE_PROBE_334455";

        var adminId = await factory.CreateUserAsync("probe-5", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await DriveStubConfigFlowToFinishAsync(createSentinel, usernameValue: "alice-third");

        var updateResp = await client.PutAsJsonAsync($"/api/plugins/instances/{instanceId}",
            new UpdatePluginInstanceRequest(
                "Stub Config Flow Renamed",
                IsEnabled: true,
                new Dictionary<string, string>
                {
                    ["username"] = "alice-third-updated",
                    ["secret"] = updateSentinel,
                }));
        updateResp.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var integrationKey = instanceId.ToString("N");
        var row = await dbContext.IntegrationSettings
            .AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == integrationKey && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(updateSentinel,
            "the UPDATE path must consult the per-instance SensitiveFieldNamesJson and re-encrypt");
        row.ValueJson.Should().NotContain(createSentinel,
            "the original ciphertext should be overwritten by the new ciphertext (sanity)");

        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("secret").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("username").GetString().Should().Be("alice-third-updated");

        var getResp = await client.GetAsync($"/api/plugins/instances/{instanceId}");
        var getBody = await getResp.Content.ReadAsStringAsync();
        getBody.Should().NotContain(updateSentinel);
        var inst = await getResp.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        inst!.Config.Should().ContainKey("secret").WhoseValue.Should().Be("***");
    }

    [Fact]
    public async Task FlatFormPlugin_uses_schema_to_encrypt_and_mask()
    {
        const string sentinel = "FLAT_FORM_PROBE_667788";
        var adminId = await factory.CreateUserAsync("probe-6", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var createResp = await client.PostAsJsonAsync("/api/plugins/instances",
            new CreatePluginInstanceRequest(
                PluginTypeId: "notifications",
                DisplayName: "Test Notifications",
                IsEnabled: false,
                new Dictionary<string, string>
                {
                    ["SmtpHost"] = "smtp.example.com",
                    ["SmtpUsername"] = "notif-user",
                    ["SmtpPassword"] = sentinel,
                }));
        createResp.IsSuccessStatusCode.Should().BeTrue("flat-form create must succeed (200/201)");
        var created = await createResp.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        created.Should().NotBeNull();
        var instanceId = created!.Id;

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await dbContext.PluginInstances
            .AsNoTracking()
            .SingleAsync(pi => pi.Id == instanceId);
        instance.SensitiveFieldNamesJson.Should().BeNull(
            "flat-form creates must NOT persist an override JSON");

        var integrationKey = instanceId.ToString("N");
        var row = await dbContext.IntegrationSettings
            .AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == integrationKey && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain(sentinel);
        using var doc = JsonDocument.Parse(row.ValueJson);
        doc.RootElement.GetProperty("SmtpPassword").GetString().Should().StartWith("enc:");
        doc.RootElement.GetProperty("SmtpHost").GetString().Should().Be("smtp.example.com");

        var getResp = await client.GetAsync($"/api/plugins/instances/{instanceId}");
        var body = await getResp.Content.ReadAsStringAsync();
        body.Should().NotContain(sentinel);
        var inst = await getResp.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        inst!.Config.Should().ContainKey("SmtpPassword").WhoseValue.Should().Be("***");
        inst.Config.Should().ContainKey("SmtpHost").WhoseValue.Should().Be("smtp.example.com");
    }

    [Fact]
    public async Task Options_flow_secret_the_instance_never_recorded_is_encrypted_and_masked()
    {
        const string sentinel = "OPTIONS_FLOW_UNRECORDED_SECRET_PROBE_9f3a";
        var adminId = await factory.CreateUserAsync("options-flow-unrecorded-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        var instanceId = await factory.CreatePluginInstanceAsync("stub-config-flow", "Options Unrecorded", isEnabled: false);

        var start = await client.PostAsync($"/api/plugins/{instanceId}/options-flow/start", null);
        start.StatusCode.Should().Be(HttpStatusCode.OK);
        var flowId = (await start.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;
        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?> { ["username"] = "alice", ["secret"] = sentinel }));
        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "wrong" }));
        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "ok" }));
        var done = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));
        (await done.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>())!.Done.Should().BeTrue();

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var integrationKey = instanceId.ToString("N");
            var row = await dbContext.IntegrationSettings.AsNoTracking()
                .SingleAsync(r => r.IntegrationKey == integrationKey && r.SettingKey == "settings");
            row.ValueJson.Should().NotContain(sentinel, "the options flow's own sensitive field is encrypted at rest");
            using var doc = JsonDocument.Parse(row.ValueJson);
            doc.RootElement.GetProperty("secret").GetString().Should().StartWith("enc:");
            var recorded = (await dbContext.PluginInstances.AsNoTracking().SingleAsync(pi => pi.Id == instanceId)).SensitiveFieldNamesJson;
            JsonSerializer.Deserialize<string[]>(recorded!).Should().Contain("secret");
        }

        var get = await client.GetFromJsonAsync<PluginInstanceResponse>($"/api/plugins/instances/{instanceId}");
        get!.Config.Should().ContainKey("secret").WhoseValue.Should().Be("***");
        get.Config.Should().ContainKey("username").WhoseValue.Should().Be("alice");
    }

    private async Task<Guid> DriveStubConfigFlowToFinishAsync(string sensitiveSentinel, string usernameValue)
    {
        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new { pluginTypeId = "stub-config-flow" });
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = start!.FlowId;

        var s1 = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1",
                new Dictionary<string, object?>
                {
                    ["username"] = usernameValue,
                    ["secret"] = sensitiveSentinel,
                }));
        s1.StatusCode.Should().Be(HttpStatusCode.OK);

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "wrong" }));
        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "ok" }));

        var doneResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));
        doneResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var done = await doneResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        done!.Done.Should().BeTrue();
        done.PluginInstanceId.Should().NotBeNull();
        return done.PluginInstanceId!.Value;
    }
}
