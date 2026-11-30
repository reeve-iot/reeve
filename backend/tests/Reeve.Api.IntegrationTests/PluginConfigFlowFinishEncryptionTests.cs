using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginConfigFlowFinishEncryptionTests
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;

    public PluginConfigFlowFinishEncryptionTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        this.client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task ConfigFlow_Finish_writes_sensitive_field_encrypted_in_integration_settings_row()
    {
        const string sensitiveSentinel = "TESTSECRET_xyz123_db";
        var adminId = await factory.CreateUserAsync("finish-enc-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await RunStubConfigFlowToFinishAsync(sensitiveSentinel);

        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var integrationKey = instanceId.ToString("N");
        var row = await dbContext.IntegrationSettings
            .AsNoTracking()
            .SingleAsync(s => s.IntegrationKey == integrationKey && s.SettingKey == "settings");

        row.ValueJson.Should().NotContain(sensitiveSentinel,
            "config-flow Finish must encrypt Sensitive=true fields before they reach integration_settings.value_json (data-at-rest fix)");

        using var doc = System.Text.Json.JsonDocument.Parse(row.ValueJson);
        doc.RootElement.TryGetProperty("secret", out var secretEl).Should().BeTrue();
        var secretValue = secretEl.GetString();
        secretValue.Should().NotBeNull().And.StartWith("enc:",
            "the sensitive field's value must be stored with the enc: ciphertext prefix");

        doc.RootElement.TryGetProperty("username", out var usernameEl).Should().BeTrue();
        usernameEl.GetString().Should().Be("alice-enc",
            "non-sensitive fields must NOT be encrypted (only fields declared Sensitive=true on a flow step)");
    }

    [Fact]
    public async Task ConfigFlow_Finish_returns_masked_sensitive_field_via_GetInstance()
    {
        const string sensitiveSentinel = "TESTSECRET_xyz123_mask";
        var adminId = await factory.CreateUserAsync("finish-mask-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var instanceId = await RunStubConfigFlowToFinishAsync(sensitiveSentinel);

        var response = await client.GetAsync($"/api/plugins/instances/{instanceId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var instance = await response.Content.ReadFromJsonAsync<PluginInstanceResponse>();
        instance.Should().NotBeNull();

        instance!.Config.Should().ContainKey("secret");
        instance.Config["secret"].Should().Be("***",
            "GET /api/plugins/instances/{id} must redact sensitive fields for config-flow plugins too (masking fix)");

        var rawBody = await response.Content.ReadAsStringAsync();
        rawBody.Should().NotContain(sensitiveSentinel,
            "the API response body must not contain the plaintext sensitive value anywhere");

        instance.Config.Should().ContainKey("username").WhoseValue.Should().Be("alice-enc-mask",
            "non-sensitive fields are not masked");
    }

    private async Task<Guid> RunStubConfigFlowToFinishAsync(string sensitiveSentinel)
    {
        var startResp = await client.PostAsJsonAsync("/api/plugins/config-flow/start",
            new { pluginTypeId = "stub-config-flow" });
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        var flowId = start!.FlowId;

        var usernameValue = sensitiveSentinel.EndsWith("_mask")
            ? "alice-enc-mask"
            : "alice-enc";

        var s1 = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step1",
                new Dictionary<string, object?> { ["username"] = usernameValue, ["secret"] = sensitiveSentinel }));
        s1.StatusCode.Should().Be(HttpStatusCode.OK);

        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "wrong" }));
        await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "ok" }));

        var doneResp = await client.PostAsJsonAsync($"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));
        doneResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var done = await doneResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        done.Should().NotBeNull();
        done!.Done.Should().BeTrue();
        done.PluginInstanceId.Should().NotBeNull().And.NotBe(Guid.Empty);

        return done.PluginInstanceId!.Value;
    }
}
