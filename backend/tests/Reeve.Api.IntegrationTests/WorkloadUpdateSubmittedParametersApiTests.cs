using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadUpdateSubmittedParametersApiTests : IAsyncLifetime
{
    private const string WorkloadId = "adapter";
    private const string DeclaredParameter = "logLevel";

    private readonly string pluginTypeId = $"update-params-{Guid.NewGuid():N}";

    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public WorkloadUpdateSubmittedParametersApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        factory.PoolsAcceptEveryBuild = true;
    }

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.GitHubHttpResponder = null;
        factory.PoolsAcceptEveryBuild = false;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task An_update_carries_the_operator_edited_parameters_onto_the_staged_intent()
    {
        var repoId = await SeedRepositoryAsync("octocat/update-params");

        var instanceId = await ArrangeInstalledInstanceAsync(repoId, "debug");
        (await ReadStoredParametersAsync())[DeclaredParameter].Should().Be("debug",
            "arrange: the deployed workload must carry the value the update then edits");

        var update = await InstallAsync(repoId, "1.1.0", "trace", instanceId);
        update.IsSuccessStatusCode.Should().BeTrue(await update.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var intentId = (await update.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>())!.WorkloadUpdateIntentId;
        intentId.Should().NotBeNull("the update must return the intent it staged");
        var intent = await db.Workloads().Set<WorkloadUpdateIntent>().AsNoTracking().SingleAsync(i => i.Id == intentId);

        var submitted = intent.ReadOperatorParameters();
        submitted.Should().NotBeEmpty(
            "the update returns before the install path's parameter apply, so the intent is the only thing that can "
            + "carry the edit to the tick that renders the sidecar spec");
        submitted[DeclaredParameter].Should().Be("trace",
            $"the operator edited '{DeclaredParameter}' in the update wizard and the deploy must use that value");
    }

    [Fact]
    public async Task The_edited_value_is_not_written_onto_the_running_workload_at_initiation()
    {
        var repoId = await SeedRepositoryAsync("octocat/update-params-deferred");

        var instanceId = await ArrangeInstalledInstanceAsync(repoId, "debug");
        (await InstallAsync(repoId, "1.1.0", "trace", instanceId)).IsSuccessStatusCode.Should().BeTrue();

        (await ReadStoredParametersAsync())[DeclaredParameter].Should().Be("debug",
            "the running row keeps the deployed value until the orchestrator commits at Completed");
    }

    private async Task<Guid> ArrangeInstalledInstanceAsync(Guid repoId, string logLevel)
    {
        (await InstallAsync(repoId, "1.0.0", logLevel)).IsSuccessStatusCode.Should().BeTrue(
            "arrange: the plugin type must install before an instance of it can exist");

        var create = await factory.CreateInstanceAfterInstallAsync(
            pluginTypeId, "Update Params Instance",
            new Dictionary<string, string?>(StringComparer.Ordinal) { [DeclaredParameter] = logLevel },
            isEnabled: true);
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        return (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!.Id;
    }

    private async Task<IReadOnlyDictionary<string, string?>> ReadStoredParametersAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var instanceId = await db.PluginInstances.AsNoTracking()
            .Where(p => p.PluginTypeId == pluginTypeId)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync();
        instanceId.Should().NotBeNull($"the arrange must have added a plugin instance for '{pluginTypeId}'");

        var row = await db.Workloads().WorkloadInstances.AsNoTracking()
            .SingleAsync(w => w.GroupInstanceId == instanceId!.Value && w.WorkloadId == WorkloadId);
        return row.GetResolvedParameters();
    }

    private async Task<Guid> SeedRepositoryAsync(string slug)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"update-params-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);

        var dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);
        var repoId = Guid.NewGuid();
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

            db.PluginRepositories.Add(new PluginRepository(
                repoId, slug, "Update Params Plugin", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow));
            foreach (var version in new[] { "1.0.0", "1.1.0" })
            {
                db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                    Guid.NewGuid(), repoId, version, clock.UtcNow,
                    BuildManifest(sha, version),
                    $"https://github.com/{slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
                    sha, isYanked: false, clock.UtcNow));
            }

            await db.SaveAllAsync();
        }

        ConfigureAssetDownload(dllBytes);
        return repoId;
    }

    private string BuildManifest(string sha, string version) => $$"""
    {
      "pluginTypeId": "{{pluginTypeId}}",
      "version": "{{version}}",
      "displayName": "Update Params Plugin",
      "dllAssetName": "{{HelloWorldManifest.DllAssetName}}",
      "minSdkVersion": "{{DeclaredManifests.MinSdkVersion}}",
      "declared": {{HelloWorldManifest.SectionJson}},
      "sha256": "{{sha}}",
      "permissions": [ { "code": "workloads.deploy", "required": true } ],
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "{{WorkloadId}}",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "single-node",
            "parameters": [
              { "name": "{{DeclaredParameter}}", "type": "text", "displayName": "Log level" }
            ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private void ConfigureAssetDownload(byte[] dllBytes)
        => factory.GitHubHttpResponder = (req, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new ByteArrayContent(dllBytes),
            };
            resp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            resp.Content.Headers.ContentLength = dllBytes.LongLength;
            return Task.FromResult(resp);
        };

    private Task<HttpResponseMessage> InstallAsync(Guid repoId, string version, string logLevel, Guid? instanceId = null)
        => factory.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                version,
                "Update Params Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [DeclaredParameter] = logLevel,
                },
                InstanceId: instanceId));
}
