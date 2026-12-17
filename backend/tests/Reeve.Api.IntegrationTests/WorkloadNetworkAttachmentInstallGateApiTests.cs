using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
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
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Testing;
using Reeve.Workloads.Providers.Kubernetes;

using Reeve.Workloads.Domain.Network;
using Reeve.Infrastructure.Workloads.Consent;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadNetworkAttachmentInstallGateApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    private const string WorkloadId = "adapter";
    private const string AttachmentName = "iot-macvlan";

    private readonly string pluginTypeId = $"network-gate-hello-world-{Guid.NewGuid():N}";

    public WorkloadNetworkAttachmentInstallGateApiTests(ReeveApiFactory factory)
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
    public async Task A_PerNode_operatorNetwork_install_with_no_node_eligibility_selector_is_refused()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/pernode-plugin", "1.0.0", kind: "per-node");
        ConfigureAssetDownload(dll);

        var evaluator = ScriptedEvaluator(_ => new NetworkAttachmentEvaluation
        {
            Checks =
            [
                PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present"),
                PreflightCheck.Fail(
                    NetworkAttachmentCheckIds.NodeEligibility,
                    PreflightSeverity.Error,
                    "This workload fans out across every matching node, but no node-eligibility selector scopes "
                        + "it to the nodes that carry the attachment's parent interface."),
            ],
        });
        using var gate = CreateGateFactory(evaluator);

        var response = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("node-eligibility selector");

        await AssertInstallLeftNothingBehindAsync(repoId);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.Workloads().WorkloadInstances.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task A_NAD_that_does_not_exist_is_refused_with_the_attachment_reason()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/missing-nad-plugin", "1.0.0");
        ConfigureAssetDownload(dll);

        var enumeration = ScriptedEnumeration(new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items = [new WorkloadNetworkAttachmentDto { Name = "some-other-nad" }],
        });
        using var gate = CreateGateFactory(evaluator: null, enumeration: enumeration);

        var response = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("NetworkAttachmentDefinition");
        body.Should().Contain(AttachmentName);

        await AssertInstallLeftNothingBehindAsync(repoId);
    }

    [Fact]
    public async Task An_install_made_while_enumeration_is_unavailable_is_refused_with_the_attachment_reason()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/unavailable-plugin", "1.0.0");
        ConfigureAssetDownload(dll);

        var enumeration = ScriptedEnumeration(new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items = [],
            UnavailableReason = WorkloadNetworkAttachmentUnavailableReasons.Forbidden,
        });
        using var gate = CreateGateFactory(evaluator: null, enumeration: enumeration);

        var response = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync())
            .Should().Contain(WorkloadNetworkAttachmentUnavailableReasons.Forbidden);

        await AssertInstallLeftNothingBehindAsync(repoId);
    }

    [Theory]
    [InlineData("unknown-attachment")]
    [InlineData("provider-fault")]
    [InlineData("per-node-fan-out-without-selector")]
    public async Task Every_blocking_id_refuses_at_the_server_side_gate(string blockingCase)
    {
        await SeedAdministratorAsync();
        var kind = blockingCase == "per-node-fan-out-without-selector" ? "per-node" : "single-node";
        var (repoId, dll) = await SeedDeploymentReleaseAsync($"octocat/attachment-{blockingCase}", "1.0.0", kind: kind);
        ConfigureAssetDownload(dll);

        var evaluator = ScriptedEvaluator(_ => blockingCase switch
        {
            "unknown-attachment" => ExistsError(
                $"No NetworkAttachmentDefinition named '{AttachmentName}' is readable in reeve's workloads namespace."),
            "provider-fault" => ExistsError(
                $"Reeve could not enumerate the cluster networks (reason: "
                    + $"{WorkloadNetworkAttachmentUnavailableReasons.ProviderUnavailable})."),
            "per-node-fan-out-without-selector" => new NetworkAttachmentEvaluation
            {
                Checks =
                [
                    PreflightCheck.Fail(
                        NetworkAttachmentCheckIds.NodeEligibility, PreflightSeverity.Error,
                        "no node-eligibility selector scopes this fan-out"),
                ],
            },

            _ => throw new InvalidOperationException($"unscripted case '{blockingCase}'"),
        });
        using var gate = CreateGateFactory(evaluator);

        var response = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity,
            $"the '{blockingCase}' case must refuse at the gate, not at the advisory preview");
        await AssertInstallLeftNothingBehindAsync(repoId);
        await AssertRefusalAuditedAsync(repoId);
    }

    [Fact]
    public async Task An_install_body_that_still_carries_the_retired_attestation_field_is_accepted()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/old-client-plugin", "1.0.0");
        ConfigureAssetDownload(dll);
        using var gate = CreateGateFactory(ScriptedEvaluator(_ => Existing()));
        var body = JsonSerializer.SerializeToNode(
            new InstallPluginFromRepositoryRequest(
                "1.0.0",
                "Network Gate Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: OperatorNetworkParameters()),
            JsonSerializerOptions.Web)!.AsObject();
        body["networkAttachmentAttestation"] = new System.Text.Json.Nodes.JsonObject { ["note"] = "old client" };

        var response = await gate.CreateClient().PostAsJsonAsync($"/api/plugins/repositories/{repoId}/install", body);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_ipv6_required_workload_installs_onto_an_existing_attachment_through_the_real_evaluator()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/ipv6-required-plugin", "1.0.0", ipv6Required: true);
        ConfigureAssetDownload(dll);

        var enumeration = ScriptedEnumeration(new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items = [new WorkloadNetworkAttachmentDto { Name = AttachmentName }],
        });
        using var gate = CreateGateFactory(evaluator: null, enumeration: enumeration);

        var response = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "the attachment exists by name and nothing about IPv6 is judged: "
                + await response.Content.ReadAsStringAsync());
        enumeration.Calls.Should().BeGreaterThan(0, "the install observed the attachment through the enumeration");
    }

    [Fact]
    public async Task A_slot_only_operatorNetwork_install_has_the_slot_name_checked_by_the_gate()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/slot-only-plugin", "1.0.0");
        ConfigureAssetDownload(dll);

        var evaluator = ScriptedEvaluator(_ => Existing());
        var enumeration = ScriptedEnumeration(new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items = [new WorkloadNetworkAttachmentDto { Name = AttachmentName }],
        });
        using var gate = CreateGateFactory(evaluator, enumeration);

        var response = await InstallAsync(gate, repoId, "1.0.0", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            ["net.iot"] = AttachmentName,
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        evaluator.Requests.Should().ContainSingle().Which.Attachments.Select(attachment => attachment.Name)
            .Should().Equal(AttachmentName);
    }

    [Theory]
    [InlineData("exists")]
    [InlineData("manual-not-applicable")]
    public async Task An_existing_or_manual_attachment_installs(string cell)
    {
        await SeedAdministratorAsync();
        var repoId = await AssertCellAsync(cell, cell == "exists"
            ? _ => Existing()
            : _ => new NetworkAttachmentEvaluation
            {
                Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "manual provider", PreflightSeverity.Info)],
            });

        using var scope = factory.Services.CreateScope();
        var grants = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginGrants.AsNoTracking().ToListAsync();
        DeploymentGrantPrecedence.ForSource(grants, repoId, pluginTypeId).Should().NotBeNull("the install landed");
    }

    [Fact]
    public async Task An_auto_update_of_an_operatorNetwork_workload_proceeds_without_refusing()
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync("octocat/autoupdate-plugin", "1.0.0");
        ConfigureAssetDownload(dll);
        var evaluator = ScriptedEvaluator(_ => Existing());
        using var gate = CreateGateFactory(evaluator);

        var install = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());
        install.StatusCode.Should().Be(HttpStatusCode.Created,
            $"v1 must install: {await install.Content.ReadAsStringAsync()}");

        var instanceId = await factory.AddPluginInstanceAfterInstallAsync(pluginTypeId, "Autoupdate Instance", isEnabled: true);

        var subscribe = await gate.CreateClient().PostAsJsonAsync(
            $"/api/plugins/types/{pluginTypeId}/auto-update", new SetAutoUpdateModeRequest("FollowLatestMinor"));
        subscribe.StatusCode.Should().Be(HttpStatusCode.OK,
            $"the subscription must be created: {await subscribe.Content.ReadAsStringAsync()}");
        await SeedReleaseAsync(repoId, "octocat/autoupdate-plugin", "1.1.0", dll);

        evaluator.Requests.Clear();
        evaluator.Script = _ => ExistsError("the network vanished (test)");

        using (var scope = gate.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<PluginRepositoryService>();
            await service.ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);
        }

        evaluator.Requests.Should().BeEmpty(
            "the auto-update leg performs NO attachment evaluation — there is no actor to answer a refusal, "
                + "so refusing would be unfixable");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var staged = await db.AuditEntries
                .Where(a => a.EventType == "plugin.update.workload_intent_started")
                .ToListAsync();
            staged.Should().ContainSingle("the auto-update ran exactly once");
            staged[0].MetadataJson.Should().Contain("1.1.0");
            staged[0].MetadataJson.Should().NotContain("workload_network_attachment_refused",
                "the auto-update leg must PROCEED, not refuse");
            (await db.AuditEntries.CountAsync(a => a.EventType == "plugin.autoupdate.applied"))
                .Should().Be(0, "a staged rollout is audited as applied only once it commits");

            var subscription = await db.PluginAutoUpdateSubscriptions.AsNoTracking()
                .FirstAsync(s => s.PluginTypeId == pluginTypeId);
            subscription.LastAppliedVersion.Should().NotBe("1.1.0",
                "the version is applied when the rollout commits, not when it is staged");
            subscription.AutoUpdateAttempts.Should().Be(1);
            subscription.AutoUpdateAttemptStartedUtc.Should().NotBeNull("the next sweep pass settles that rollout");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_non_operatorNetwork_install_performs_no_attachment_evaluation(bool declaresAttachmentSlot)
    {
        await SeedAdministratorAsync();
        var (repoId, dll) = await SeedDeploymentReleaseAsync(
            $"octocat/no-eval-{declaresAttachmentSlot}", "1.0.0", withAttachmentSlot: declaresAttachmentSlot);
        ConfigureAssetDownload(dll);

        var evaluator = ScriptedEvaluator(_ => Existing());
        var enumeration = ScriptedEnumeration(new WorkloadNetworkAttachmentListResponse
        {
            Provider = KubernetesProvider.Id,
            Items = [],
        });
        using var gate = CreateGateFactory(evaluator, enumeration);

        var parameters = declaresAttachmentSlot
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.ClusterMode,
            }
            : null;

        var response = await InstallAsync(gate, repoId, "1.0.0", parameters);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            $"an unattached install is unaffected by this epic: {await response.Content.ReadAsStringAsync()}");
        evaluator.Requests.Should().BeEmpty("an unattached install acquires no network evaluation it never had");
        enumeration.Calls.Should().Be(0, "nor an enumeration read");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        DeploymentGrantPrecedence.ForSource(await db.PluginGrants.AsNoTracking().ToListAsync(), repoId, pluginTypeId)
            .Should().NotBeNull("the install landed");
    }

    private async Task<Guid> AssertCellAsync(
        string cell,
        Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation> script)
    {
        var (repoId, dll) = await SeedDeploymentReleaseAsync($"octocat/cell-{cell}", "1.0.0");
        ConfigureAssetDownload(dll);

        var evaluator = ScriptedEvaluator(script);
        using var gate = CreateGateFactory(evaluator);

        var response = await InstallAsync(gate, repoId, "1.0.0", OperatorNetworkParameters());

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            $"cell '{cell}' must be ALLOWED: {await response.Content.ReadAsStringAsync()}");

        return repoId;
    }

    private async Task AssertInstallLeftNothingBehindAsync(
        Guid repoId, int expectedInstances = 0, int expectedWorkloadRows = 0)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        (await db.PluginGrants.CountAsync(g => g.RepositoryId == repoId)).Should().Be(0, "no grant");
        (await db.PluginInstances.CountAsync(i => i.PluginTypeId == pluginTypeId))
            .Should().Be(expectedInstances, "no instance was created by the refused install");
        (await db.Workloads().WorkloadInstances.CountAsync())
            .Should().Be(expectedWorkloadRows, "no workload row was created by the refused install");

        var options = scope.ServiceProvider.GetRequiredService<IOptions<PluginsOptions>>().Value;
        var repoDir = Path.Combine(PluginRepositoryService.ResolveInstallRoot(options), repoId.ToString("D"));
        Directory.Exists(repoDir).Should().BeFalse("the refusal precedes any on-disk write");
    }

    private async Task AssertRefusalAuditedAsync(Guid repoId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries
            .Where(a => a.EventType == "plugin.install.failed")
            .ToListAsync();

        audit.Should().Contain(a => a.MetadataJson != null
            && a.MetadataJson.Contains("workload_network_attachment_refused", StringComparison.Ordinal),
            "the refusal is audited exactly like the workload_privilege_determination_failed arm");
    }

    private async Task SeedAdministratorAsync()
        => TestAuthHandler.UserId = await factory.CreateUserAsync("network-gate-admin", SeedIds.AdministratorRoleId);

    private static Dictionary<string, string?> OperatorNetworkParameters() => new(StringComparer.Ordinal)
    {
        [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = AttachmentName,
    };

    private async Task<(Guid RepoId, byte[] Dll)> SeedDeploymentReleaseAsync(
        string slug,
        string version,
        string kind = "single-node",
        bool ipv6Required = false,
        bool withAttachmentSlot = true)
    {
        var dllBytes = await LoadFixtureDllAsync();
        var repoId = Guid.NewGuid();

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            db.PluginRepositories.Add(new PluginRepository(
                repoId, slug, "Network Gate Plugin", null, true, PluginRepositoryProvider.GitHub,
                TestAuthHandler.UserId, clock.UtcNow));
            await db.SaveAllAsync();
        }

        await SeedReleaseAsync(repoId, slug, version, dllBytes, kind, ipv6Required, withAttachmentSlot);
        return (repoId, dllBytes);
    }

    private async Task SeedReleaseAsync(
        Guid repoId,
        string slug,
        string version,
        byte[] dllBytes,
        string kind = "single-node",
        bool ipv6Required = false,
        bool withAttachmentSlot = true)
    {
        var sha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, version, clock.UtcNow,
            BuildManifest(version, sha, kind, ipv6Required, withAttachmentSlot),
            $"https://github.com/{slug}/releases/download/v{version}/{HelloWorldManifest.DllAssetName}",
            sha, isYanked: false, clock.UtcNow));
        await db.SaveAllAsync();
    }

    private string BuildManifest(
        string version, string sha, string kind, bool ipv6Required, bool withAttachmentSlot)
    {
        var network = withAttachmentSlot
            ? $$"""
                "network": {
                  "ipv6Required": {{(ipv6Required ? "true" : "false")}},
                  "attachments": [ { "parameter": "net.iot", "description": "The operator's IoT segment." } ]
                },
                "parameters": [
                  { "name": "net.iot", "type": "networkAttachment", "displayName": "IoT network" }
                ],
                """
            : "";

        return $$"""
        {
          "pluginTypeId": "{{pluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Network Gate Plugin",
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
                "kind": "{{kind}}",
                {{network}}
                "health": { "mode": "adapter-session" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """;
    }

    private static async Task<byte[]> LoadFixtureDllAsync()
        => await File.ReadAllBytesAsync(
            HelloWorldManifest.DllPath);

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
        IReadOnlyDictionary<string, string?>? deploymentParameters)
        => gate.CreateClient().PostAsJsonAsync(
            $"/api/plugins/repositories/{repoId}/install",
            new InstallPluginFromRepositoryRequest(
                version,
                "Network Gate Instance",
                IsEnabled: false,
                AcknowledgedAnomalies: new[] { "unsigned_install" },
                WorkloadConsentAcknowledged: true,
                DeploymentParameters: deploymentParameters));

    private WebApplicationFactory<Program> CreateGateFactory(
        ScriptedNetworkAttachmentEvaluator? evaluator,
        ScriptedNetworkAttachmentEnumeration? enumeration = null)
        => factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            if (evaluator is not null)
            {
                services.RemoveAll<INetworkAttachmentEvaluator>();
                services.AddSingleton<INetworkAttachmentEvaluator>(evaluator);
            }

            if (enumeration is not null)
            {
                services.RemoveAll<INetworkAttachmentEnumerationService>();
                services.AddSingleton<INetworkAttachmentEnumerationService>(enumeration);
            }
        }));

    private static ScriptedNetworkAttachmentEvaluator ScriptedEvaluator(
        Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation> script)
        => new() { Script = script };

    private static ScriptedNetworkAttachmentEnumeration ScriptedEnumeration(
        WorkloadNetworkAttachmentListResponse response)
        => new(response);

    private sealed class ScriptedNetworkAttachmentEvaluator : INetworkAttachmentEvaluator
    {
        public Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation>? Script { get; set; }

        public List<NetworkAttachmentEvaluationRequest> Requests { get; } = [];

        public Task<NetworkAttachmentEvaluation> EvaluateAsync(
            NetworkAttachmentEvaluationRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Script?.Invoke(request) ?? NetworkAttachmentEvaluation.NotEvaluated);
        }
    }

    private sealed class ScriptedNetworkAttachmentEnumeration(WorkloadNetworkAttachmentListResponse response)
        : INetworkAttachmentEnumerationService
    {
        public int Calls { get; private set; }

        public Task<WorkloadNetworkAttachmentListResponse> ListAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(response);
        }
    }

    private static NetworkAttachmentEvaluation Existing() => new()
    {
        Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present")],
    };

    private static NetworkAttachmentEvaluation ExistsError(string message) => new()
    {
        Checks = [PreflightCheck.Fail(NetworkAttachmentCheckIds.Exists, PreflightSeverity.Error, message)],
    };
}
