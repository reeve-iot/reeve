using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Testing;
using Reeve.Workloads.Providers.Kubernetes;

using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.Domain;
namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadParameterEditNetworkGateApiTests : IAsyncLifetime
{
    private const string PluginTypeId = "acme.zwave";
    private const string WorkloadId = "controller";
    private const string AttachmentName = "iot-macvlan";
    private const string ProductionLanAttachment = "prod-lan-macvlan";
    private const string ParentNic = "eth0.100";


    private IReadOnlyList<string> missingAttachments = [];

    private readonly ReeveApiFactory factory;
    private readonly List<WebApplicationFactory<Program>> derivedFactories = [];
    private readonly List<HttpClient> clients = [];
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public WorkloadParameterEditNetworkGateApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public ValueTask InitializeAsync() => new ValueTask(factory.ResetDatabaseAsync());

    public ValueTask DisposeAsync()
    {
        TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.WorkloadsApprove);
        TestAuthHandler.ExcludedPermissions.Remove(PermissionCodes.SecretsBind);
        TestAuthHandler.UserId = defaultUserId;

        foreach (var client in clients)
        {
            client.Dispose();
        }

        foreach (var derived in derivedFactories)
        {
            derived.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task An_attachment_swap_without_workloads_approve_is_403_and_changes_nothing()
    {
        var (client, instanceId, evaluator) = await ArrangeAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkloadsApprove);
        evaluator.Script = _ => throw new InvalidOperationException(
            "the 403 must precede evaluation — no provider read for an unauthorized caller");

        var response = await PutParametersAsync(client, instanceId, SwapBody());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertUnchangedAsync(instanceId);
    }

    [Fact]
    public async Task Binding_a_workload_password_without_secrets_bind_is_403_and_changes_nothing()
    {
        var (client, instanceId, _) = await ArrangeAsync();
        var previousUserId = TestAuthHandler.UserId;
        TestAuthHandler.UserId = Guid.NewGuid();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.SecretsBind);

        var response = await PutParametersAsync(client, instanceId, new WorkloadParameterEditRequest
        {
            Parameters = new Dictionary<string, string?> { ["apiPassword"] = "ref:vault:apps/bridge#password" },
        });
        TestAuthHandler.UserId = previousUserId;

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertUnchangedAsync(instanceId);
        using var scope = factory.Services.CreateScope();
        var instance = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>()
            .Workloads().WorkloadInstances.AsNoTracking().SingleAsync(row => row.Id == instanceId);
        instance.GetResolvedParameters().Should().NotContainKey("apiPassword");
    }

    [Fact]
    public async Task A_new_password_reference_is_saved_and_audited_without_its_value()
    {
        var (client, instanceId, _) = await ArrangeAsync(withSecretProvider: true);
        var response = await PutParametersAsync(client, instanceId, PasswordBody("ref:vault:apps/bridge#password"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(item => item.Id == instanceId);
        var audit = await db.AuditEntries.SingleAsync(entry => entry.EventType == "secrets.bind"
            && entry.Scope == "PluginInstance" && entry.Description.Contains(row.GroupInstanceId.ToString()));
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.GetProperty("workload").GetString().Should().Be(WorkloadId);
        metadata.RootElement.GetProperty("field").GetString().Should().Be("apiPassword");
        metadata.RootElement.GetProperty("reference").GetString().Should().Be("ref:vault:apps/bridge#password");
        row.GetResolvedParameters().Should().ContainKey("apiPassword");
    }

    [Fact]
    public async Task An_unchanged_password_reference_can_be_resubmitted_without_secrets_bind()
    {
        var (client, instanceId, _) = await ArrangeAsync(withSecretProvider: true);
        await StorePasswordReferenceAsync(instanceId, "ref:vault:apps/bridge#password");
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.SecretsBind);

        var response = await PutParametersAsync(client, instanceId, PasswordBody("ref:vault:apps/bridge#password"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.CountAsync(entry => entry.EventType == "secrets.bind" || entry.EventType == "secrets.unbind"))
            .Should().Be(0);
    }

    [Fact]
    public async Task Omitting_a_password_reference_from_a_partial_edit_preserves_it_without_secrets_bind()
    {
        var (client, instanceId, _) = await ArrangeAsync(withSecretProvider: true);
        await StorePasswordReferenceAsync(instanceId, "ref:vault:apps/bridge#password");
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.SecretsBind);

        var response = await PutParametersAsync(client, instanceId, new WorkloadParameterEditRequest
        {
            Parameters = AttachedParameters(),
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(item => item.Id == instanceId);
        row.GetResolvedParameters().Should().ContainKey("apiPassword");
        (await db.AuditEntries.CountAsync(entry => entry.EventType == "secrets.bind" || entry.EventType == "secrets.unbind"))
            .Should().Be(0);
    }

    [Fact]
    public async Task Removing_a_password_reference_is_audited_as_unbind()
    {
        var (client, instanceId, _) = await ArrangeAsync(withSecretProvider: true);
        await StorePasswordReferenceAsync(instanceId, "ref:vault:apps/bridge#password");

        var response = await PutParametersAsync(client, instanceId, new WorkloadParameterEditRequest
        {
            Parameters = new Dictionary<string, string?> { ["apiPassword"] = null },
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(item => item.Id == instanceId);
        var audit = await db.AuditEntries.SingleAsync(entry => entry.EventType == "secrets.unbind"
            && entry.Scope == "PluginInstance" && entry.Description.Contains(row.GroupInstanceId.ToString()));
        using var metadata = JsonDocument.Parse(audit.MetadataJson!);
        metadata.RootElement.GetProperty("workload").GetString().Should().Be(WorkloadId);
        metadata.RootElement.GetProperty("field").GetString().Should().Be("apiPassword");
        metadata.RootElement.GetProperty("reference").GetString().Should().Be("ref:vault:apps/bridge#password");
        row.GetResolvedParameters().GetValueOrDefault("apiPassword").Should().BeNull();
    }

    [Theory]
    [InlineData("ref:missing:apps/bridge#password")]
    [InlineData("ref:vault:outside/bridge#password")]
    public async Task Unknown_provider_or_disallowed_path_is_400_and_leaves_parameters_unchanged(string reference)
    {
        var (client, instanceId, _) = await ArrangeAsync(withSecretProvider: true);

        var response = await PutParametersAsync(client, instanceId, PasswordBody(reference));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>()
            .Workloads().WorkloadInstances.AsNoTracking().SingleAsync(instance => instance.Id == instanceId);
        row.GetResolvedParameters().Should().NotContainKey("apiPassword");
    }

    [Fact]
    public async Task The_same_attachment_swap_WITH_workloads_approve_is_accepted()
    {
        var (client, instanceId, evaluator) = await ArrangeAsync();
        evaluator.Script = _ => Satisfied();

        var response = await PutParametersAsync(client, instanceId, SwapBody());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertSwapAppliedAsync(instanceId);
    }

    [Fact]
    public async Task A_node_Error_refuses_the_edit_and_changes_nothing()
    {
        var (client, instanceId, evaluator) = await ArrangeAsync();
        evaluator.Script = _ => new NetworkAttachmentEvaluation
        {
            Checks =
            [
                PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present"),
                PreflightCheck.Fail(NetworkAttachmentCheckIds.NodeEligibility, PreflightSeverity.Error, "no eligible node (test)"),
            ],
        };

        var response = await PutParametersAsync(client, instanceId, SwapBody());

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("no eligible node (test)");
        await AssertUnchangedAsync(instanceId);
    }

    [Fact]
    public async Task An_edit_body_that_still_carries_the_retired_attestation_field_is_applied()
    {
        var (client, instanceId, evaluator) = await ArrangeAsync();
        evaluator.Script = _ => Satisfied();
        var body = JsonSerializer.SerializeToNode(SwapBody(), JsonSerializerOptions.Web)!.AsObject();
        body["networkAttachmentAttestation"] = new System.Text.Json.Nodes.JsonObject { ["note"] = "old client" };

        var response = await client.PutAsJsonAsync($"/api/workloads/{instanceId}/parameters", body);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await AssertSwapAppliedAsync(instanceId);
    }

    [Fact]
    public async Task A_swap_onto_an_existing_network_applies_the_edit_and_records_the_consent()
    {
        var (client, instanceId, evaluator) = await ArrangeAsync();
        evaluator.Script = _ => Satisfied();

        var response = await PutParametersAsync(client, instanceId, SwapBody());
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var grant = await db.PluginGrants.SingleAsync();
        var recordedProfile = await scope.ServiceProvider.GetRequiredService<IDeploymentConsentStore>().GetProfileAsync(
            grant.RepositoryId, grant.PluginTypeId, CancellationToken.None);

        recordedProfile.Should().NotBeNull();
    }

    [Fact]
    public async Task A_redeploy_over_a_pinned_attachment_that_no_longer_exists_is_refused_with_its_name()
    {
        var (client, instanceId, _) = await ArrangeAsync();
        await PinAsync(instanceId);
        missingAttachments = [AttachmentName];

        var response = await client.PostAsync($"/api/workloads/{instanceId}/redeploy", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(AttachmentName).And.Contain("no longer exists");
    }

    [Fact]
    public async Task A_redeploy_over_a_pinned_attachment_that_exists_proceeds()
    {
        var (client, instanceId, _) = await ArrangeAsync();
        await PinAsync(instanceId);

        var response = await client.PostAsync($"/api/workloads/{instanceId}/redeploy", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Saving_the_same_network_is_an_ordinary_save()
    {
        var (client, instanceId, evaluator) = await ArrangeAsync();
        evaluator.Script = _ => throw new InvalidOperationException("the same network must not reach the route gate");
        await PinAsync(instanceId);
        var sameNetwork = AttachedParameters();
        sameNetwork["logLevel"] = "debug";

        var response = await PutParametersAsync(client, instanceId, new WorkloadParameterEditRequest { Parameters = sameNetwork });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        instance.ReadAttachmentPin().Value.Should().BeEquivalentTo(
            new { AttachmentNames = new[] { AttachmentName } },
            "the pin is rebuilt from the consented names alone");
    }

    private async Task PinAsync(Guid instanceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await db.Workloads().WorkloadInstances.SingleAsync(i => i.Id == instanceId);
        instance.PinAttachment(
            new WorkloadAttachmentPin
            {
                Mode = WorkloadNetworkMode.OperatorNetwork,
                AttachmentNames = [AttachmentName],
            },
            scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow);
        await db.SaveAllAsync();
    }

    private async Task<(HttpClient Client, Guid InstanceId, ScriptedEvaluator Evaluator)> ArrangeAsync(bool withSecretProvider = false)
    {
        TestAuthHandler.UserId = await factory.CreateUserAsync("param-edit-network-gate", SeedIds.AdministratorRoleId);

        var evaluator = new ScriptedEvaluator();
        var enumeration = new ScriptedEnumeration();
        var inputs = new ScriptedInputsProvider();
        var existence = Substitute.For<IWorkloadProvider>();
        existence.GetAttachmentExistenceAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => WorkloadAttachmentExistence.Read(missingAttachments));
        var providers = Substitute.For<IWorkloadProviderRegistry>();
        providers.TryResolve(Arg.Any<WorkloadProviderId>()).Returns(existence);

        var derived = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<INetworkAttachmentEvaluator>();
            services.AddSingleton<INetworkAttachmentEvaluator>(evaluator);
            services.RemoveAll<INetworkAttachmentEnumerationService>();
            services.AddSingleton<INetworkAttachmentEnumerationService>(enumeration);
            services.RemoveAll<IPinnedNetworkDriftReader>();
            services.AddScoped<IPinnedNetworkDriftReader>(sp => new PinnedNetworkDriftReader(
                providers, sp.GetRequiredService<ILogger<PinnedNetworkDriftReader>>()));
            services.RemoveAll<IWorkloadReconcileInputsProvider>();
            services.AddSingleton<IWorkloadReconcileInputsProvider>(inputs);
            if (withSecretProvider)
            {
                services.RemoveAll<ISecretProviderRegistry>();
                services.AddSingleton<ISecretProviderRegistry>(new TestSecretProviderRegistry());
            }

            UnitKinds.Remove(services, kind => kind != DemoContentSeedRuns.Kind);
        }));
        derivedFactories.Add(derived);

        Guid instanceId;
        using (var scope = derived.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
            var now = clock.UtcNow;

            var instance = WorkloadInstance.Create(
                Guid.NewGuid(), Guid.NewGuid(), PluginTypeId, WorkloadId, now);
            instance.SetProvider(KubernetesProvider.Id, now);
            instance.SetAppliedSpecHash("sha256:applied", now);
            instance.SetResolvedParameters(AttachedParameters(), now);
            instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, now);
            instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
            db.Workloads().WorkloadInstances.Add(instance);

            var grant = new PluginGrant(
                Guid.NewGuid(), PluginTypeId,
                grantedCodes: ["workloads.deploy"],
                grantedDeviceTypes: [],
                grantedHosts: [],
                createdAtUtc: now,
                installedVersion: "1.0.0");
            grant.SetConsentedProfile(
                new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
                {
                    [WorkloadId] = WorkloadPrivilegeRequirements.FromWorkload(
                        BuildAttachableManifest(),
                        AttachedParameters().ToDictionary(kv => kv.Key, kv => kv.Value!, StringComparer.Ordinal),
                        KubernetesProvider.Descriptor),
                })
                {
                    AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [WorkloadId] = [AttachmentName] },
                },
                now);
            db.PluginGrants.Add(grant);

            await db.SaveAllAsync();
            instanceId = instance.Id;
        }

        var client = derived.CreateClient();
        clients.Add(client);
        return (client, instanceId, evaluator);
    }

    private static Task<HttpResponseMessage> PutParametersAsync(
        HttpClient client, Guid instanceId, WorkloadParameterEditRequest body)
        => client.PutAsJsonAsync($"/api/workloads/{instanceId}/parameters", body);

    private static WorkloadParameterEditRequest PasswordBody(string value) => new()
    {
        Parameters = new Dictionary<string, string?> { ["apiPassword"] = value },
    };

    private async Task StorePasswordReferenceAsync(Guid instanceId, string reference)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Workloads().WorkloadInstances.SingleAsync(instance => instance.Id == instanceId);
        var codec = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
        var protectedValues = codec.ProtectNamedParameters(
            new Dictionary<string, string?> { ["apiPassword"] = reference }, ["apiPassword"]);
        row.SetResolvedParameters(new Dictionary<string, string?> { ["apiPassword"] = protectedValues["apiPassword"] },
            scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow);
        await db.SaveAllAsync();
    }

    private static WorkloadParameterEditRequest SwapBody() => new()
    {
        Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["serialPort"] = "/dev/ttyUSB0",
            ["logLevel"] = "info",
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
                WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = ProductionLanAttachment,
        },
    };

    private static Dictionary<string, string?> AttachedParameters() => new(StringComparer.Ordinal)
    {
        ["serialPort"] = "/dev/ttyUSB0",
        ["logLevel"] = "info",
        [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
            WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = AttachmentName,
    };

    private async Task AssertUnchangedAsync(Guid instanceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(i => i.Id == instanceId);

        instance.GetResolvedParameters()[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter]
            .Should().Be(AttachmentName, "the swap must not persist");
        instance.AppliedSpecHash.Should().Be("sha256:applied", "AppliedSpecHash must be untouched");
        instance.State.Should().Be(WorkloadInstanceState.Healthy, "no rollout may be started");
    }

    private async Task AssertSwapAppliedAsync(Guid instanceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(i => i.Id == instanceId);

        instance.GetResolvedParameters()[WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter]
            .Should().Be(ProductionLanAttachment);
        instance.AppliedSpecHash.Should().BeNull("the applied hash is cleared so the rollout fires");
        instance.State.Should().Be(WorkloadInstanceState.Deploying);
    }

    private static WorkloadManifest BuildAttachableManifest() => new()
    {
        Id = WorkloadId,
        DisplayName = "Z-Wave controller",
        Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/zwave", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.SingleNode,
        Privileges = new WorkloadPrivileges { Devices = [new WorkloadDevice { Parameter = "serialPort" }] },
        Network = new WorkloadNetwork
        {
            Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "net.iot" }],
        },
        Parameters =
        [
            new WorkloadParameter { Name = "serialPort", Type = WorkloadParameterType.DevicePath, Required = true },
            new WorkloadParameter { Name = "net.iot", Type = WorkloadParameterType.NetworkAttachment },
            new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text, Default = "info" },
            new WorkloadParameter { Name = "apiPassword", Type = WorkloadParameterType.Password },
        ],
        Health = new WorkloadHealth
        {
            Mode = new WorkloadHealthMode("adapter-session"), HeartbeatSeconds = 30,
        },
    };

    private static NetworkAttachmentEvaluation Satisfied() => new()
    {
        Checks = [PreflightCheck.Pass(NetworkAttachmentCheckIds.Exists, "present")],
    };

    private sealed class ScriptedEvaluator : INetworkAttachmentEvaluator
    {
        public Func<NetworkAttachmentEvaluationRequest, NetworkAttachmentEvaluation>? Script { get; set; }

        public Task<NetworkAttachmentEvaluation> EvaluateAsync(
            NetworkAttachmentEvaluationRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(Script?.Invoke(request) ?? NetworkAttachmentEvaluation.NotEvaluated);
    }

    private sealed class ScriptedEnumeration : INetworkAttachmentEnumerationService
    {
        public Task<WorkloadNetworkAttachmentListResponse> ListAsync(CancellationToken cancellationToken)
            => Task.FromResult(new WorkloadNetworkAttachmentListResponse
            {
                Provider = KubernetesProvider.Id,
                Items =
                [
                    new WorkloadNetworkAttachmentDto { Name = AttachmentName },
                    new WorkloadNetworkAttachmentDto { Name = ProductionLanAttachment },
                ],
            });
    }

    private sealed class ScriptedInputsProvider : IWorkloadReconcileInputsProvider
    {
        public Task<WorkloadReconcileInputsResult> GetInputsAsync(
            WorkloadInstance instance, CancellationToken cancellationToken = default)
            => Task.FromResult(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
            {
                WorkloadManifest = BuildAttachableManifest(),
                ResolvedParameters = instance.GetResolvedParameters(),
                Settings = new WorkloadOrchestratorSettings(),
                Bootstrap = new WorkloadBootstrapContext
                {
                    InstanceId = instance.Id,
                    SecretName = "reeve-wl-secret",
                },
                EffectiveProvider = KubernetesProvider.Descriptor,
                Namer = DefaultWorkloadResourceNamer.Instance,
                InstallationId = "test-install",
            }));
    }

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
