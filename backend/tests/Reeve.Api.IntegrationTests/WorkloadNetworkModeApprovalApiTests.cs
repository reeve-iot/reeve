using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Plugins;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Testing;
using Reeve.Workloads.Providers.Kubernetes;

using Reeve.Workloads.Domain.Network;
using Reeve.Infrastructure.Workloads.Consent;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadNetworkModeApprovalApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private const string WorkloadId = "adapter";
    private const string AttachmentName = "lan-attachment";

    private readonly string pluginTypeId = $"network-mode-hello-world-{Guid.NewGuid():N}";

    private const string ParentNic = "eth0.100";

    public WorkloadNetworkModeApprovalApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        factory.Clock.Reset();
        factory.GitHubHttpResponder = null;
    }

    [Fact]
    public async Task An_integrations_manage_only_caller_selecting_operatorNetwork_is_refused()
    {
        var (repoId, dll) = await SeedReleaseAsync(
            "octocat/resolved-approve", "1.0.0", ManifestShape.AuthorDeclaredNetworkModeOnly);
        ConfigureAssetDownload(dll);
        await ActAsIntegrationsManageOnlyAsync();

        using var gate = CreateGateFactory(evaluator: null);
        var response = await InstallAsync(gate, repoId, "1.0.0", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "selecting operatorNetwork requires workloads.approve — the RESOLVED overload is what sees the choice: "
            + await response.Content.ReadAsStringAsync());

        await AssertNothingInstalledAsync(repoId);
        await AssertForbiddenAuditedAsync("workloads_approve_required");
    }

    [Fact]
    public async Task A_slot_declaring_workload_requires_approve_even_in_cluster_mode()
    {
        var (repoId, dll) = await SeedReleaseAsync(
            "octocat/slot-declares-approve", "1.0.0", ManifestShape.AttachmentSlot);
        ConfigureAssetDownload(dll);
        await ActAsIntegrationsManageOnlyAsync();

        using var gate = CreateGateFactory(evaluator: null);
        var response = await InstallAsync(gate, repoId, "1.0.0", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.ClusterMode,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "declaring an attachment slot is itself a red-list element — it returned false before this epic");

        await AssertNothingInstalledAsync(repoId);
    }

    [Fact]
    public async Task An_operatorNetwork_install_with_an_empty_attachment_list_is_refused_with_the_resolvers_typed_code()
    {
        var (repoId, dll) = await SeedReleaseAsync("octocat/empty-attachment", "1.0.0", ManifestShape.AttachmentSlot);
        ConfigureAssetDownload(dll);
        await SeedAdministratorAsync();

        using var gate = CreateGateFactory(evaluator: null);
        var response = await InstallAsync(gate, repoId, "1.0.0", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = "",
        });

        response.IsSuccessStatusCode.Should().BeFalse("this is a HARD failure, not a warning");
        var body = await response.Content.ReadAsStringAsync();

        body.Should().Contain(PluginRepositoryService.WorkloadParameterValueInvalidReason,
            "the refusal carries its own typed code, not the generic privilege-determination one — the two are "
            + "different diagnoses and only one of them names a field the operator can fix");
        body.Should().Contain(WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter,
            "the resolver's own parameter name reaches the caller so the wizard can point at the field");
        body.Should().Contain(WorkloadNetworkAttachmentGrammar.OperatorNetworkMode);

        await AssertNothingInstalledAsync(repoId);
    }

    [Fact]
    public async Task The_submitted_acknowledgement_corresponds_to_the_profile_actually_recorded()
    {
        await SeedAdministratorAsync();

        var (staleRepo, dll) = await SeedReleaseAsync(
            "octocat/stale-acknowledgement", "1.0.0", ManifestShape.AttachmentSlot);
        ConfigureAssetDownload(dll);

        using (var gate = CreateGateFactory(SatisfiedEvaluator()))
        {
            var refused = await InstallAsync(
                gate, staleRepo, "1.0.0", OperatorNetworkParameters(), consentAcknowledged: false);

            refused.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("workload_consent_required",
                "the panel the operator acknowledged was computed for the DECLARED posture, so it does not cover "
                + "the operatorNetwork one they then selected");
            await AssertNothingInstalledAsync(staleRepo);
        }

        var (matchingRepo, dll2) = await SeedReleaseAsync(
            "octocat/matching-acknowledgement", "1.0.0", ManifestShape.AttachmentSlot);
        ConfigureAssetDownload(dll2);

        using (var gate = CreateGateFactory(SatisfiedEvaluator()))
        {
            var accepted = await InstallAsync(
                gate, matchingRepo, "1.0.0", OperatorNetworkParameters(), consentAcknowledged: true);

            accepted.StatusCode.Should().Be(HttpStatusCode.Created,
                await accepted.Content.ReadAsStringAsync());
        }

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var consent = scope.ServiceProvider.GetRequiredService<IDeploymentConsentStore>();
        var recordedProfile = await consent.GetProfileAsync(matchingRepo, pluginTypeId, CancellationToken.None);

        recordedProfile.Should().NotBeNull("the install recorded a consented profile");
        recordedProfile!.Workloads[WorkloadId].NetworkMode
            .Should().Be(WorkloadNetworkMode.OperatorNetwork,
                "the posture the operator acknowledged is the posture that was STORED — the assertion Allows() "
                + "cannot make, because both of its sides derive from the same parameters");
        recordedProfile.Workloads[WorkloadId].HostNetwork
            .Should().BeFalse("the boolean follows the resolved mode, so the two can never disagree");
    }

    [Fact]
    public async Task A_pool_refusal_of_an_install_covered_by_recorded_consent_writes_no_consent_audit_entry()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedReleaseAsync("octocat/pool-before-consent", "1.0.0", ManifestShape.AttachmentSlot);
        await SeedAdditionalReleaseAsync(repoId, "octocat/pool-before-consent", "1.1.0", dll, ManifestShape.AttachmentSlot);
        ConfigureAssetDownload(dll);
        using var gate = CreateGateFactory(SatisfiedEvaluator());
        (await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters(), consentAcknowledged: true))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        var refused = await gate.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                "1.1.0",
                "Network Mode Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: false,
                DeploymentParameters: OperatorNetworkParameters(),
                PoolId: "no-such-pool"));

        refused.IsSuccessStatusCode.Should().BeFalse();
        (await ConsentCoveredEntriesAsync()).Should().Be(0, "the pool is refused before the consent gate runs");

        var accepted = await InstallAsync(gate, repoId, "1.1.0", OperatorNetworkParameters(), consentAcknowledged: false);

        accepted.IsSuccessStatusCode.Should().BeTrue(await accepted.Content.ReadAsStringAsync());
        (await ConsentCoveredEntriesAsync()).Should().Be(1, "without the pool refusal the same request is covered by the recorded consent");
    }

    private async Task<int> ConsentCoveredEntriesAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == "plugin.install.consent_covered");
    }

    private async Task SeedAdditionalReleaseAsync(Guid repoId, string slug, string version, byte[] dll, ManifestShape shape)
    {
        var sha = Convert.ToHexString(SHA256.HashData(dll)).ToLowerInvariant();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, clock.UtcNow,
            BuildManifest(version, sha, shape),
            $"https://github.com/{slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            sha, isYanked: false, clock.UtcNow));
        await db.SaveAllAsync();
    }

    [Fact]
    public async Task The_advisory_preview_checks_do_not_relieve_the_install_gate()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedReleaseAsync("octocat/advisory-only", "1.0.0", ManifestShape.AttachmentSlot);
        ConfigureAssetDownload(dll);

        var evaluator = ScriptedEvaluator(_ => new NetworkAttachmentEvaluation
        {
            Checks =
            [
                PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present"),
                PreflightCheck.Fail(
                    NetworkAttachmentCheckIds.NodeEligibility, PreflightSeverity.Error,
                    "No node-eligibility selector scopes this workload to the attachment's nodes."),
            ],
        });
        using var gate = CreateGateFactory(evaluator);
        var client = gate.CreateClient();

        var preview = await client.PostAsJsonAsync(
            "/api/workloads/install-preview/preflight",
            new WorkloadPreflightPreviewRequest
            {
                RepositoryId = repoId,
                Version = "1.0.0",
                Provider = KubernetesProvider.Id,
                Parameters = OperatorNetworkParameters(),
            });

        preview.StatusCode.Should().Be(HttpStatusCode.OK,
            "the advisory mirror is read-only and POST-repeatable: every outcome is a 200 with an honest flag");
        var previewBody = await preview.Content.ReadFromJsonAsync<WorkloadPreflightPreviewResponse>();
        previewBody!.Workloads.SelectMany(w => w.Checks).Select(c => c.Id)
            .Should().Contain(NetworkAttachmentCheckIds.NodeEligibility,
                "the mirror surfaces the network-attachment family so the wizard's Next button reflects the gate");
        previewBody.HasBlockingError.Should().BeTrue("…and rolls it up, so Next is not falsely green");

        var install = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        install.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity,
            "the install gate is the authoritative gate — the advisory preview grants nothing and relieves nothing");
        await AssertNothingInstalledAsync(repoId);
    }

    private async Task SeedAdministratorAsync()
        => TestAuthHandler.UserId = await factory.CreateUserAsync("network-mode-admin", SeedIds.AdministratorRoleId);

    private async Task ActAsIntegrationsManageOnlyAsync()
    {
        var roleId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.Roles.Add(new Role(roleId, $"integrations-manage-only-{roleId:N}",
                "integrations.manage WITHOUT workloads.approve — test role", isSystem: false));
            db.RolePermissions.Add(new RolePermission(roleId, SeedIds.PermissionIntegrationsManageId));
            await db.SaveAllAsync();
        }

        TestAuthHandler.UserId = await factory.CreateUserAsync($"manage-only-{roleId:N}", roleId);
    }

    private static Dictionary<string, string?> OperatorNetworkParameters() => new(StringComparer.Ordinal)
    {
        [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
            WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = AttachmentName,
    };

    private async Task AssertNothingInstalledAsync(Guid repoId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        (await db.PluginGrants.CountAsync(g => g.RepositoryId == repoId)).Should().Be(0, "no grant row");
        (await db.PluginInstances.CountAsync(i => i.PluginTypeId == pluginTypeId))
            .Should().Be(0, "no plugin instance — GET /api/workloads therefore shows nothing for it");
        (await db.Workloads().WorkloadInstances.CountAsync()).Should().Be(0, "no workload row");

        var options = scope.ServiceProvider.GetRequiredService<IOptions<PluginsOptions>>().Value;
        var repoDir = Path.Combine(PluginRepositoryService.ResolveInstallRoot(options), repoId.ToString("D"));
        Directory.Exists(repoDir).Should().BeFalse("the refusal precedes any on-disk write");
    }

    private async Task AssertForbiddenAuditedAsync(string reason)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries.Where(a => a.EventType == "plugin.install.forbidden").ToListAsync();

        audit.Should().Contain(a => a.MetadataJson != null
            && a.MetadataJson.Contains(reason, StringComparison.Ordinal),
            "the refusal is audited with a stable reason, so a denied install is triageable");
    }

    private enum ManifestShape
    {
        AttachmentSlot,

        AuthorDeclaredNetworkModeOnly,
    }

    private async Task<(Guid RepoId, byte[] Dll)> SeedReleaseAsync(string slug, string version, ManifestShape shape)
    {
        var dllBytes = await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);
        var repoId = Guid.NewGuid();
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();

        db.PluginRepositories.Add(new PluginRepository(
            repoId, slug, "Network Mode Plugin", null, true, PluginRepositoryProvider.GitHub,
            TestAuthHandler.UserId, clock.UtcNow));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, clock.UtcNow,
            BuildManifest(version, sha, shape),
            $"https://github.com/{slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            sha, isYanked: false, clock.UtcNow));
        await db.SaveAllAsync();

        return (repoId, dllBytes);
    }

    private string BuildManifest(string version, string sha, ManifestShape shape)
    {
        var workloadBody = shape switch
        {
            ManifestShape.AttachmentSlot => """
                "network": {
                  "attachments": [ { "parameter": "net.iot", "description": "The operator's IoT segment." } ]
                },
                "parameters": [
                  { "name": "net.iot", "type": "networkAttachment", "displayName": "IoT network" }
                ],
                """,

            ManifestShape.AuthorDeclaredNetworkModeOnly => """
                "parameters": [
                  {
                    "name": "network.mode",
                    "type": "enum",
                    "displayName": "Network mode",
                    "enumValues": [ "cluster", "hostNetwork", "operatorNetwork" ]
                  }
                ],
                """,

            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };

        return $$"""
        {
          "pluginTypeId": "{{pluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Network Mode Plugin",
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
                {{workloadBody}}
                "health": { "mode": "adapter-session" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;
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

    private static Task<HttpResponseMessage> InstallAsync(
        WebApplicationFactory<Program> gate,
        Guid repoId,
        string version,
        IReadOnlyDictionary<string, string?>? deploymentParameters,
        bool consentAcknowledged = true)
        => gate.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                version,
                "Network Mode Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: consentAcknowledged,
                DeploymentParameters: deploymentParameters));

    private WebApplicationFactory<Program> CreateGateFactory(ScriptedNetworkAttachmentEvaluator? evaluator)
        => factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            if (evaluator is not null)
            {
                services.RemoveAll<INetworkAttachmentEvaluator>();
                services.AddSingleton<INetworkAttachmentEvaluator>(evaluator);
            }
        }));

    private static ScriptedNetworkAttachmentEvaluator ScriptedEvaluator(
        Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation> script)
        => new() { Script = script };

    private static ScriptedNetworkAttachmentEvaluator SatisfiedEvaluator()
        => ScriptedEvaluator(_ => new NetworkAttachmentEvaluation
        {
            Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present")],
        });

    private sealed class ScriptedNetworkAttachmentEvaluator : INetworkAttachmentEvaluator
    {
        public Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation>? Script { get; set; }

        public Task<NetworkAttachmentEvaluation> EvaluateAsync(
            NetworkAttachmentEvaluationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(Script?.Invoke(request) ?? NetworkAttachmentEvaluation.NotEvaluated);
    }
}
