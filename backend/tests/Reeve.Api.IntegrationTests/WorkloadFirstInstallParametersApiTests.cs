using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Application.Secrets;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed partial class WorkloadFirstInstallParametersApiTests : IAsyncLifetime
{
    private const string WorkloadId = "adapter";
    private const string DeclaredParameter = "logLevel";
    private const string VolumeId = "data";
    private static readonly WorkloadManifest SecretWorkloadManifest = new()
    {
        Id = WorkloadId,
        DisplayName = "Adapter",
        Image = new WorkloadImage { Ref = "registry.example.com/reeve/adapter", Digest = "sha256:" + new string('0', 64) },
        Kind = WorkloadKind.SingleNode,
        Parameters = [new WorkloadParameter { Name = "apiPassword", Type = WorkloadParameterType.Password }],
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    private readonly string pluginTypeId = $"first-install-params-{Guid.NewGuid():N}";

    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly List<WebApplicationFactory<Program>> derivedFactories = [];

    public WorkloadFirstInstallParametersApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public ValueTask InitializeAsync() => new ValueTask(factory.ResetDatabaseAsync());

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Remove(Reeve.Domain.Permissions.PermissionCodes.SecretsBind);
        factory.GitHubHttpResponder = null;
        factory.PoolsAcceptEveryBuild = false;
        foreach (var derived in derivedFactories) derived.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_first_install_carries_the_operator_parameters_onto_the_workload_the_create_materializes()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-params");

        (await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "trace",
        })).IsSuccessStatusCode.Should().BeTrue("arrange: the type must install before an instance of it can exist");

        var create = await CreateInstanceAsync(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "trace",
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());

        var row = await ReadWorkloadRowAsync();
        var stored = row.GetResolvedParameters();
        stored.Should().ContainKey(DeclaredParameter,
            "the operator typed a value into the wizard's Parameters step and both calls carried it, so the row the "
            + "create materializes must store it — otherwise the deploy the same wizard then streams runs on the "
            + $"author's declaration instead. Workload row {row.Id} is {row.State}/{row.StateReason} and stores: "
            + (stored.Count == 0 ? "<nothing>" : string.Join(", ", stored.Keys.OrderBy(k => k, StringComparer.Ordinal))));
        stored[DeclaredParameter].Should().Be("trace");
    }

    [Fact]
    public async Task A_first_install_without_secrets_bind_is_refused_before_creating_installation_or_grant()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-secret-denied");
        var previousUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = await CreateUserWithInstallPermissionsButNoSecretsBindAsync(
            $"first-install-no-bind-{Guid.NewGuid():N}");

        var response = await InstallAsync(repoId, new Dictionary<string, string?>
        {
            ["apiPassword"] = "ref:vault:apps/bridge#private-key",
        });
        TestAuthHandler.UserId = previousUserId;

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstallations.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(0);
        (await db.PluginGrants.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(0);
    }

    [Fact]
    public async Task Create_after_first_install_without_secrets_bind_is_refused_before_materialization()
    {
        var repoId = await SeedRepositoryAsync("octocat/create-secret-denied");
        (await InstallAsync(repoId, new Dictionary<string, string?>())).IsSuccessStatusCode.Should().BeTrue();
        var previousUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = await CreateUserWithInstallPermissionsButNoSecretsBindAsync(
            $"create-no-bind-{Guid.NewGuid():N}");

        var response = await CreateInstanceAsync(new Dictionary<string, string?>
        {
            ["apiPassword"] = "ref:vault:apps/bridge#private-key",
        });
        TestAuthHandler.UserId = previousUserId;

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstances.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(0);
        (await db.Workloads().WorkloadInstances.CountAsync(row => row.WorkloadId == WorkloadId)).Should().Be(0);
    }

    [Fact]
    public async Task Repository_secret_refusal_does_not_write_instance_config_or_advance_installed_manifest()
    {
        var repoId = await SeedRepositoryAsync("octocat/repository-secret-refusal");
        (await InstallAsync(repoId, new Dictionary<string, string?>())).IsSuccessStatusCode.Should().BeTrue();
        var create = await CreateInstanceAsync(new Dictionary<string, string?>());
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        using var beforeScope = factory.Services.CreateScope();
        var beforeDb = beforeScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await beforeDb.PluginInstances.AsNoTracking().SingleAsync(row => row.PluginTypeId == pluginTypeId);
        var instanceId = instance.Id;
        var revision = instance.ConfigRevision;
        var beforeConfig = await beforeScope.ServiceProvider.GetRequiredService<IInstanceConfigReader>()
            .GetRawInstanceConfigAsync(instanceId);
        await AddReleaseAsync(repoId, "1.1.0");

        var previousUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = await CreateUserWithInstallPermissionsButNoSecretsBindAsync(
            $"repository-no-bind-{Guid.NewGuid():N}");
        var response = await factory.CreateClient().PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.1.0", "First Install Params Instance", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"],
                Config: new Dictionary<string, string> { ["endpoint"] = "must-not-persist" },
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: new Dictionary<string, string?>
                    { ["apiPassword"] = "ref:vault:apps/bridge#private-key" },
                InstanceId: instanceId));
        TestAuthHandler.UserId = previousUserId;

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var afterScope = factory.Services.CreateScope();
        var afterDb = afterScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await afterDb.PluginInstances.AsNoTracking().SingleAsync(row => row.Id == instanceId))
            .ConfigRevision.Should().Be(revision);
        (await afterScope.ServiceProvider.GetRequiredService<IInstanceConfigReader>().GetRawInstanceConfigAsync(instanceId))
            .Should().BeEquivalentTo(beforeConfig);
        (await afterDb.PluginInstallations.AsNoTracking().SingleAsync(row => row.PluginTypeId == pluginTypeId))
            .InstalledVersion.Should().Be("1.0.0");
    }

    private async Task<Guid> CreateUserWithInstallPermissionsButNoSecretsBindAsync(string userName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var roleId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        db.Roles.Add(new Role(roleId, $"Install without secret binding ({userName})", "Integration test role", false));
        db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionIntegrationsManageId));
        db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionWorkloadsApproveId));
        db.Users.Add(new User(userId, userName, userName, $"{userName}@example.com", UserStatus.Active, false));
        db.UserRoles.Add(new UserRole(userId, roleId, clock.UtcNow));
        await db.SaveChangesAsync();
        return userId;
    }

    [Fact]
    public async Task A_first_install_password_reference_is_written_and_audited_without_the_value()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-secret-bound");
        var secretHost = WithSecretProvider();
        var client = secretHost.CreateClient();
        var parameters = new Dictionary<string, string?> { ["apiPassword"] = "ref:vault:apps/bridge#private-key" };

        var install = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Secret workload", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"], WorkloadConsentAcknowledged: true,
                DeploymentParameters: parameters));
        install.StatusCode.Should().Be(HttpStatusCode.Created, await install.Content.ReadAsStringAsync());
        var create = await secretHost.CreateInstanceAfterInstallAsync(pluginTypeId, "Secret workload", parameters);
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());

        using var scope = secretHost.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var pluginInstanceId = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == pluginTypeId)
            .Select(instance => instance.Id).SingleAsync();
        var row = await db.Workloads().WorkloadInstances.AsNoTracking()
            .SingleAsync(instance => instance.GroupInstanceId == pluginInstanceId && instance.WorkloadId == WorkloadId);
        var codec = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
        var decrypted = codec.Unprotect(SecretWorkloadManifest,
            row.GetResolvedParameters().Where(pair => pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal));
        decrypted["apiPassword"]
            .Should().Be("ref:vault:apps/bridge#private-key");
        var audit = await db.AuditEntries.SingleAsync(entry => entry.EventType == "secrets.bind"
            && entry.Scope == "PluginInstance" && entry.Description.Contains(row.GroupInstanceId.ToString()));
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.GetProperty("workload").GetString().Should().Be(WorkloadId);
        metadata.RootElement.GetProperty("field").GetString().Should().Be("apiPassword");
        metadata.RootElement.GetProperty("reference").GetString().Should().Be("ref:vault:apps/bridge#private-key");
    }

    [Fact]
    public async Task Installing_onto_an_existing_instance_audits_the_password_reference_bind_in_plugin_shape()
    {
        factory.PoolsAcceptEveryBuild = true;
        var repoId = await SeedRepositoryAsync("octocat/repository-existing-instance-secret");
        var secretHost = WithSecretProvider();
        var client = secretHost.CreateClient();
        var emptyParameters = new Dictionary<string, string?>();
        var firstInstall = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Existing instance secret", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"], WorkloadConsentAcknowledged: true,
                DeploymentParameters: emptyParameters));
        firstInstall.StatusCode.Should().Be(HttpStatusCode.Created, await firstInstall.Content.ReadAsStringAsync());
        var create = await secretHost.CreateInstanceAfterInstallAsync(pluginTypeId, "Existing instance secret", emptyParameters);
        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());

        using var scope = secretHost.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instanceId = await db.PluginInstances.AsNoTracking()
            .Where(instance => instance.PluginTypeId == pluginTypeId)
            .Select(instance => instance.Id).SingleAsync();
        var reference = "ref:vault:apps/bridge#private-key";
        var update = await client.PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Existing instance secret", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"], WorkloadConsentAcknowledged: true,
                DeploymentParameters: new Dictionary<string, string?> { ["apiPassword"] = reference },
                InstanceId: instanceId));
        update.StatusCode.Should().Be(HttpStatusCode.Created, await update.Content.ReadAsStringAsync());
        var updateResult = await update.Content.ReadFromJsonAsync<InstallPluginFromRepositoryResponse>();
        updateResult.Should().NotBeNull();
        updateResult!.Version.Should().Be("1.0.0");
        updateResult.WorkloadUpdateIntentId.Should().BeNull("an unchanged version uses the non-intercepted install path");

        var row = await db.Workloads().WorkloadInstances.AsNoTracking()
            .SingleAsync(item => item.GroupInstanceId == instanceId && item.WorkloadId == WorkloadId);
        var codec = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
        codec.Unprotect(SecretWorkloadManifest,
            row.GetResolvedParameters().Where(pair => pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal))
            ["apiPassword"].Should().Be(reference);

        var audit = await db.AuditEntries.SingleAsync(entry => entry.EventType == "secrets.bind"
            && entry.Scope == "PluginInstance" && entry.Description.Contains(instanceId.ToString()));
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.GetProperty("workload").GetString().Should().Be(WorkloadId);
        metadata.RootElement.GetProperty("field").GetString().Should().Be("apiPassword");
        metadata.RootElement.GetProperty("reference").GetString().Should().Be(reference);
    }

    [Theory]
    [InlineData("ref:missing:apps/bridge#private-key")]
    [InlineData("ref:vault:outside/bridge#private-key")]
    public async Task A_first_install_refuses_an_unknown_provider_or_disallowed_prefix_without_writing(string reference)
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-secret-invalid");
        var secretHost = WithSecretProvider();
        var response = await secretHost.CreateClient().PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest("1.0.0", "Invalid secret workload", IsEnabled: false,
                AcknowledgedAnomalies: ["unsigned_install"], WorkloadConsentAcknowledged: true,
                DeploymentParameters: new Dictionary<string, string?> { ["apiPassword"] = reference }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var scope = secretHost.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstallations.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(0);
        (await db.PluginGrants.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(0);
    }

    [Fact]
    public async Task A_workload_with_no_required_parameter_is_not_left_deployable_with_the_author_default()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-defaults");

        (await InstallAsync(repoId, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "trace",
        })).IsSuccessStatusCode.Should().BeTrue();
        (await CreateInstanceAsync(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "trace",
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        var row = await ReadWorkloadRowAsync();
        row.GetResolvedParameters().Should().NotBeEmpty(
            $"'{DeclaredParameter}' is declared but NOT required, so an empty parameter set does not park the row: "
            + $"it is {row.State}/{row.StateReason}, which the reconciler drives straight to Deploying, and the "
            + "deploy would silently use the author's declared value rather than the operator's");
    }

    [Fact]
    public async Task A_create_whose_restore_binding_is_refused_stores_no_instance_and_no_workload()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-restore");
        var restore = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [DeclaredParameter] = "trace",
            [$"existingClaim.{VolumeId}"] = "retained-adapter-data",
        };
        (await InstallAsync(repoId, restore)).IsSuccessStatusCode.Should().BeTrue();

        var create = await CreateInstanceAsync(restore);

        create.StatusCode.Should().Be(HttpStatusCode.BadRequest, await create.Content.ReadAsStringAsync());
        (await create.Content.ReadAsStringAsync()).Should().Contain("retained-adapter-data");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.PluginInstances.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(0);
        (await db.Workloads().WorkloadInstances.CountAsync(row => row.GroupId == pluginTypeId)).Should().Be(0);
    }

    [Fact]
    public async Task A_create_without_values_is_stored_when_consent_does_not_cover_the_containers()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-no-consent");
        (await InstallAsync(repoId, new Dictionary<string, string?>())).IsSuccessStatusCode.Should().BeTrue();
        using (var seeding = factory.Services.CreateScope())
        {
            var db = seeding.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await db.PluginGrants.Where(grant => grant.PluginTypeId == pluginTypeId).ExecuteDeleteAsync();
        }

        var create = await CreateInstanceAsync(new Dictionary<string, string?>());

        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        using var scope = factory.Services.CreateScope();
        var reading = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await reading.PluginInstances.CountAsync(row => row.PluginTypeId == pluginTypeId)).Should().Be(1);
        (await reading.Workloads().WorkloadInstances.CountAsync(row => row.GroupId == pluginTypeId)).Should().Be(0);
    }

    [Fact]
    public async Task One_wizard_run_on_a_plugin_whose_config_defaults_live_only_in_code_ends_with_its_workload_configured()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-code-defaults");
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { [DeclaredParameter] = "trace" };

        (await InstallAsync(repoId, parameters)).IsSuccessStatusCode.Should().BeTrue();
        var create = await factory.CreateInstanceAfterInstallAsync(
            pluginTypeId, "Matter", parameters,
            configurationSchema: [new PluginConfigField(
                "AdapterInstanceId", "Adapter instance", PluginConfigFieldType.Text, true, false, "default", null)]);

        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var instance = (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!;
        instance.Config.Should().Contain("AdapterInstanceId", "default");
        (await ReadWorkloadRowAsync(instance.Id)).GetResolvedParameters().Should().Contain(DeclaredParameter, "trace");
    }

    [Fact]
    public async Task Deleting_the_only_instance_leaves_the_installed_type_able_to_deploy_its_next_one()
    {
        var repoId = await SeedRepositoryAsync("octocat/first-install-recreate");
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { [DeclaredParameter] = "trace" };
        (await InstallAsync(repoId, parameters)).IsSuccessStatusCode.Should().BeTrue();
        var first = (await (await CreateInstanceAsync(parameters)).Content.ReadFromJsonAsync<PluginInstanceResponse>())!;

        var delete = await factory.CreateClient().DeleteAsync($"/api/plugins/instances/{first.Id}");
        delete.IsSuccessStatusCode.Should().BeTrue(await delete.Content.ReadAsStringAsync());
        var create = await CreateInstanceAsync(parameters);

        create.StatusCode.Should().Be(HttpStatusCode.Created, await create.Content.ReadAsStringAsync());
        var second = (await create.Content.ReadFromJsonAsync<PluginInstanceResponse>())!;
        (await ReadWorkloadRowAsync(second.Id)).GetResolvedParameters().Should().Contain(DeclaredParameter, "trace",
            "the type is still installed, so the consent it was installed under still covers its next instance");
    }

    private Task<HttpResponseMessage> InstallAsync(Guid repoId, IReadOnlyDictionary<string, string?> deploymentParameters)
        => factory.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                "1.0.0",
                "First Install Params Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: deploymentParameters));

    private Task<HttpResponseMessage> CreateInstanceAsync(IReadOnlyDictionary<string, string?> deploymentParameters)
        => factory.CreateInstanceAfterInstallAsync(
            pluginTypeId, "First Install Params Instance", deploymentParameters);

    private async Task<WorkloadInstance> ReadWorkloadRowAsync(Guid? pluginInstanceId = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var instanceId = pluginInstanceId ?? await db.PluginInstances.AsNoTracking()
            .Where(p => p.PluginTypeId == pluginTypeId)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync();
        instanceId.Should().NotBeNull("the create must have minted the instance the workloads hang off");

        var rows = await db.Workloads().WorkloadInstances.AsNoTracking()
            .Where(w => w.GroupInstanceId == instanceId!.Value && w.WorkloadId == WorkloadId)
            .ToListAsync();
        rows.Should().HaveCount(1,
            $"the deployment declares exactly one workload ('{WorkloadId}') and the create materializes it once");
        return rows[0];
    }

    private async Task<Guid> SeedRepositoryAsync(string slug)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"first-install-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);

        var dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);
        var repoId = Guid.NewGuid();
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

            db.PluginRepositories.Add(new PluginRepository(
                repoId, slug, "First Install Params Plugin", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow));
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, "1.0.0", clock.UtcNow,
                BuildManifest(sha),
                $"https://github.com/{slug}/releases/download/v1.0.0/{HelloWorldManifest.DllAssetName}",
                sha, isYanked: false, clock.UtcNow));

            await db.SaveAllAsync();
        }

        ConfigureAssetDownload(dllBytes);
        return repoId;
    }

    private async Task AddReleaseAsync(Guid repoId, string version, bool deploys = true)
    {
        var dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var repository = await db.PluginRepositories.AsNoTracking().SingleAsync(row => row.Id == repoId);
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(Guid.NewGuid(), repoId, version, clock.UtcNow,
            BuildManifest(sha, version, deploys),
            $"https://github.com/{repository.Slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            sha, isYanked: false, clock.UtcNow));
        await db.SaveAllAsync();
        ConfigureAssetDownload(dllBytes);
    }

    private string BuildManifest(string sha, string version = "1.0.0", bool deploys = true)
    {
        var manifest = JsonNode.Parse(DeployingManifest(sha, version))!.AsObject();
        if (!deploys)
        {
            manifest.Remove("deployment");
            manifest["permissions"] = new JsonArray();
        }

        return manifest.ToJsonString();
    }

    private string DeployingManifest(string sha, string version) => $$"""
    {
      "pluginTypeId": "{{pluginTypeId}}",
      "version": "{{version}}",
      "displayName": "First Install Params Plugin",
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
              { "name": "{{DeclaredParameter}}", "type": "text", "displayName": "Log level" },
              { "name": "apiPassword", "type": "password", "displayName": "API password" }
            ],
            "volumes": [ { "id": "{{VolumeId}}", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private WebApplicationFactory<Program> WithSecretProvider()
    {
        var derived = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<ISecretProviderRegistry>();
            services.AddSingleton<ISecretProviderRegistry>(new TestSecretProviderRegistry());
        }));
        derivedFactories.Add(derived);
        return derived;
    }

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
    private sealed class TestSecretProviderRegistry : ISecretProviderRegistry
    {
        private readonly ISecretProvider provider = new TestSecretProvider();
        public IReadOnlyCollection<ISecretProvider> Providers => [provider];
        public bool TryGet(string id, out ISecretProvider value)
        {
            value = provider;
            return string.Equals(id, provider.Id, StringComparison.Ordinal);
        }
    }

    private sealed class TestSecretProvider : ISecretProvider
    {
        public string Id => "vault";
        public string Type => "vault";
        public IReadOnlyList<string> AllowedPrefixes => ["apps"];
        public bool SupportsListing => true;
        public bool SupportsVersions => true;
        public string? HealthFailure => null;
        public Task<SecretValue> ReadAsync(string path, string key, string? version = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new SecretValue("value", version));
        public Task<IReadOnlyList<string>> ListAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> GetVersionsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<bool> CheckHealthAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
