using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Plugins;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class RequireSecretReferencesOptionsFlowTests
{
    private const string PluginTypeId = "stub-config-flow";
    private readonly ReeveApiFactory factory;

    public RequireSecretReferencesOptionsFlowTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Options_flow_finish_allows_the_existing_typed_secret_and_refuses_a_new_literal()
    {
        const string existingSecret = "stored-options-secret";
        var adminId = await factory.CreateUserAsync("options-secret-policy", SeedIds.AdministratorRoleId,
            isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISecretProviderRegistry>();
                services.AddSingleton<ISecretProviderRegistry>(new SecretProviderRegistry([new TestSecretProvider()]));
                services.RemoveAll<Microsoft.Extensions.Options.IOptionsMonitor<SecretReferenceOptions>>();
                services.AddSingleton<MutableSecretReferenceOptionsMonitor>();
                services.AddSingleton<Microsoft.Extensions.Options.IOptionsMonitor<SecretReferenceOptions>>(
                    serviceProvider => serviceProvider.GetRequiredService<MutableSecretReferenceOptionsMonitor>());
            });
        });
        var client = host.CreateClient();
        var secretReferenceOptions = host.Services.GetRequiredService<MutableSecretReferenceOptionsMonitor>();
        Guid instanceId;
        using (var scope = host.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            var created = await management.CreateInstanceAsync(adminId, new CreatePluginInstanceRequest(
                PluginTypeId,
                "Options secret policy",
                false,
                new Dictionary<string, string> { ["username"] = "operator", ["secret"] = existingSecret }),
                CancellationToken.None,
                ["secret"]);
            instanceId = created.Id;
        }

        secretReferenceOptions.SetRequireReferences(true);

        var kept = await FinishOptionsFlowAsync(client, instanceId, existingSecret);
        kept.Done.Should().BeTrue("resubmitting the stored typed secret must be accepted");
        kept.Error.Should().BeFalse();

        var refused = await FinishOptionsFlowAsync(client, instanceId, "new-literal-secret");
        refused.Done.Should().BeFalse();
        refused.Error.Should().BeTrue("a new typed literal must be refused when references are required");

        using var verifyScope = host.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.IntegrationSettings.AsNoTracking().SingleAsync(s =>
            s.IntegrationKey == instanceId.ToString("N") && s.SettingKey == "settings");
        row.ValueJson.Should().NotContain("new-literal-secret");
    }

    private static async Task<ConfigFlowSubmitResponse> FinishOptionsFlowAsync(HttpClient client, Guid instanceId,
        string secret)
    {
        var startResponse = await client.PostAsync($"/api/plugins/{instanceId}/options-flow/start", null);
        startResponse.StatusCode.Should().Be(HttpStatusCode.OK, await startResponse.Content.ReadAsStringAsync());
        var start = await startResponse.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        start.Should().NotBeNull();

        var step1 = await client.PostAsJsonAsync($"/api/plugins/config-flow/{start!.FlowId}/submit",
            new ConfigFlowSubmitRequest("step1", new Dictionary<string, object?>
            {
                ["username"] = "operator",
                ["secret"] = secret,
            }));
        step1.StatusCode.Should().Be(HttpStatusCode.OK);

        var step2First = await client.PostAsJsonAsync($"/api/plugins/config-flow/{start.FlowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "1234" }));
        step2First.StatusCode.Should().Be(HttpStatusCode.OK);
        (await step2First.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>())!.Retry.Should().BeTrue();

        var step2Second = await client.PostAsJsonAsync($"/api/plugins/config-flow/{start.FlowId}/submit",
            new ConfigFlowSubmitRequest("step2", new Dictionary<string, object?> { ["code"] = "1234" }));
        step2Second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await step2Second.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>())!.Step!.Id.Should().Be("step3");

        var finish = await client.PostAsJsonAsync($"/api/plugins/config-flow/{start.FlowId}/submit",
            new ConfigFlowSubmitRequest("step3", new Dictionary<string, object?>()));
        finish.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await finish.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>())!;
    }

    private sealed class TestSecretProvider : ISecretProvider
    {
        public string Id => "test-vault";
        public string Type => "test";
        public IReadOnlyList<string> AllowedPrefixes => ["app/"];
        public bool SupportsListing => false;
        public bool SupportsVersions => false;
        public string? HealthFailure => null;

        public Task<SecretValue> ReadAsync(string path, string key, string? version = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetVersionsAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class MutableSecretReferenceOptionsMonitor : Microsoft.Extensions.Options.IOptionsMonitor<SecretReferenceOptions>
    {
        private SecretReferenceOptions currentValue = new();

        public SecretReferenceOptions CurrentValue => currentValue;

        public SecretReferenceOptions Get(string? name) => currentValue;

        public IDisposable? OnChange(Action<SecretReferenceOptions, string?> listener) => null;

        public void SetRequireReferences(bool value) => currentValue = new SecretReferenceOptions
        {
            RequireReferences = value,
        };
    }
}
