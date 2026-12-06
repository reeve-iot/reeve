using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceInstallConsentGateTests : IDisposable
{
    private const string PluginTypeId = "my-plugin";
    private const string Version = "1.0.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Reeve.Workloads.Abstractions.IWorkloadInstanceRepository workloadRows =
        Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>();
    private readonly Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator attachmentEvaluator =
        Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>();
    private readonly Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService attachmentEnumeration =
        Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>();

    private static readonly string PrivilegedManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{Version}}",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "sha256": "{{Sha256}}",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "adapter",
            "displayName": "Adapter",
            "image": { "ref": "registry.example.com/reeve/adapter", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "single-node",
            "privileges": { "capabilities": ["NET_ADMIN"], "runAsRoot": true },
            "volumes": [ { "id": "data", "mountPath": "/data", "size": "64Mi", "criticality": "critical" } ],
            "health": { "mode": "adapter-session" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    public PluginRepositoryServiceInstallConsentGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(
                new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove }));
        attachmentEnumeration.ListAsync(Arg.Any<CancellationToken>()).Returns(
            new Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkAttachmentListResponse { Provider = KubernetesProvider.Descriptor.Id });
        attachmentEvaluator.EvaluateAsync(
                Arg.Any<Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluation.NotEvaluated);
    }

    public void Dispose() => db.Dispose();

    private void SeedPrivilegedRelease(string? manifestJson = null)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, Version, DateTimeOffset.UnixEpoch, manifestJson ?? PrivilegedManifestJson,
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{Version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private PluginRepositoryService CreateService(Reeve.Application.Configuration.IDeploymentCapabilities? capabilities = null)
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        var consentStore = Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            consentStore,
            authz,
            Substitute.For<IAuditWriter>(),
            Substitute.For<IPluginInstanceManager>(),
            settingsStore,
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            Substitute.For<IClusterMutexProvider>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                Microsoft.Extensions.Options.Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            workloadRows,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            attachmentEvaluator,
            attachmentEnumeration,
            new Reeve.Infrastructure.Workloads.Consent.AttachmentPinBuilder(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: capabilities ?? Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private static InstallPluginFromRepositoryRequest Request(bool ack) =>
        new(Version, "My Plugin", WorkloadConsentAcknowledged: ack);

    [Fact]
    public async Task Install_of_a_privileged_release_WITHOUT_acknowledgement_throws_workload_consent_required()
    {
        SeedPrivilegedRelease();

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "the install gate must REFUSE a privileged deployment install with no consent acknowledgement");
        ex.Which.Reason.Should().Be("workload_consent_required",
            "the join-point threads request.WorkloadConsentAcknowledged into the gate → MissingAcknowledgement → 422");
    }

    private static readonly Reeve.Application.Configuration.IDeploymentCapabilities InstallSwitchedOff =
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);

    [Fact]
    public async Task An_actor_install_is_refused_while_plugin_install_is_switched_off()
    {
        SeedPrivilegedRelease();

        var act = () => CreateService(InstallSwitchedOff).InstallAsync(actorId, repoId, Request(ack: true), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("plugin-install");
    }

    [Fact]
    public async Task A_system_install_passes_the_gate_while_plugin_install_is_switched_off()
    {
        SeedPrivilegedRelease();

        var act = () => CreateService(InstallSwitchedOff).InstallAsync(
            actorId, repoId, Request(ack: false), CancellationToken.None, Reeve.Application.Configuration.CapabilityCaller.System);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "the install ran on as far as the consent gate, which is past the capability gate");
        ex.Which.Reason.Should().Be("workload_consent_required");
    }

    [Fact]
    public async Task An_actor_install_reaches_the_consent_gate_while_plugin_install_is_on()
    {
        SeedPrivilegedRelease();

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>();
        ex.Which.Reason.Should().Be("workload_consent_required");
    }

    private void SeedConsentedGrant(
        string consentedManifestJson, string installedVersion = "0.9.0", bool permitsDeployment = true,
        IReadOnlyDictionary<string, string?>? consentedParameters = null, bool recordedNames = true)
    {
        var deployment = PluginRepositoryService.ParseManifest(consentedManifestJson).Deployment!;
        var codes = permitsDeployment ? new List<string> { DeploymentGrantPrecedence.DeployCode } : [];
        var grant = new PluginGrant(
            repoId, PluginTypeId, codes, [], [], DateTimeOffset.UnixEpoch, installedVersion: installedVersion);
        var profile = PluginRepositoryService.DeriveConsentedDeploymentProfile(
            deployment, consentedParameters, KubernetesProvider.Descriptor);
        grant.SetConsentedProfile(
            recordedNames ? profile : profile with { AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) },
            DateTimeOffset.UnixEpoch);
        db.PluginGrants.Add(grant);
        db.SaveChanges();
    }

    private static readonly string NarrowerConsentedManifestJson =
        PrivilegedManifestJson.Replace("""
        "privileges": { "capabilities": ["NET_ADMIN"], "runAsRoot": true }
        """.Trim(), """
        "privileges": { "runAsRoot": true }
        """.Trim(), StringComparison.Ordinal);

    [Fact]
    public async Task Update_whose_privilege_set_is_UNCHANGED_does_not_require_a_fresh_acknowledgement()
    {
        SeedPrivilegedRelease();
        SeedConsentedGrant(PrivilegedManifestJson);

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None);

        var thrown = await Record.ExceptionAsync(act);
        if (thrown is PluginInstallFailedException installFailure)
        {
            installFailure.Reason.Should().NotBe("workload_consent_required",
                "the candidate profile is ⊆ the recorded consent, so nothing new is being approved");
        }
    }

    [Fact]
    public async Task A_revoked_deployment_grant_cannot_cover_a_privileged_install()
    {
        SeedPrivilegedRelease();
        SeedConsentedGrant(PrivilegedManifestJson, permitsDeployment: false);

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "a grant that no longer permits deployment does not speak for the module, whatever profile it carries");
        ex.Which.Reason.Should().Be("workload_consent_required",
            "the operator revoked the deploy code, so the next privileged install must ask again");
    }

    [Fact]
    public async Task An_install_after_the_uninstall_cleared_the_consent_asks_again()
    {
        SeedPrivilegedRelease();
        SeedConsentedGrant(PrivilegedManifestJson);

        await Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db).RemoveAsync(PluginTypeId, CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        db.PluginGrants.Should().ContainSingle(
            "the row is still here, so a re-prompt that needed it gone would be measuring the wrong thing");

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "a reinstall is a fresh approval: the consent the previous install was given went with it");
        ex.Which.Reason.Should().Be("workload_consent_required",
            "the gate answers MissingAcknowledgement, which the join point turns into this 422 reason");
    }

    [Fact]
    public async Task Update_whose_privilege_set_ESCALATES_still_requires_the_acknowledgement()
    {
        SeedPrivilegedRelease();
        SeedConsentedGrant(NarrowerConsentedManifestJson);

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginInstallFailedException>(
            "a capability beyond the recorded consent is exactly what the acknowledgement exists to catch");
        ex.Which.Reason.Should().Be("workload_consent_required");
    }

    [Fact]
    public async Task Install_of_a_privileged_release_WITH_acknowledgement_proceeds_past_the_gate()
    {
        SeedPrivilegedRelease();

        var act = () => CreateService().InstallAsync(actorId, repoId, Request(ack: true), CancellationToken.None);

        var thrown = await Record.ExceptionAsync(act);
        thrown.Should().NotBeNull("the un-stubbed download seam fails — but that proves execution PASSED the gate");
        if (thrown is PluginInstallFailedException installFailure)
        {
            installFailure.Reason.Should().NotBe("workload_consent_required",
                "with the acknowledgement present the gate must ALLOW; any failure must come from a LATER step");
        }
    }

    private static readonly Reeve.Application.Configuration.IDeploymentCapabilities PrivilegedInstallSwitchedOff =
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PrivilegedInstall);

    private static async Task AssertPassedTheCapabilityGate(Func<Task> act)
    {
        var thrown = await Record.ExceptionAsync(act);
        thrown.Should().NotBeOfType<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
    }

    [Fact]
    public async Task An_actor_consent_to_a_privileged_install_is_refused_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease();

        var act = () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(actorId, repoId, Request(ack: true), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("privileged-install");
    }

    [Fact]
    public async Task An_actor_consent_to_a_privileged_install_passes_while_privileged_install_is_on()
    {
        SeedPrivilegedRelease();

        await AssertPassedTheCapabilityGate(
            () => CreateService().InstallAsync(actorId, repoId, Request(ack: true), CancellationToken.None));
    }

    [Fact]
    public async Task A_system_consent_to_a_privileged_install_passes_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease();

        await AssertPassedTheCapabilityGate(() => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, Request(ack: true), CancellationToken.None, Reeve.Application.Configuration.CapabilityCaller.System));
    }

    [Fact]
    public async Task A_consent_that_stays_inside_the_baseline_passes_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease(NarrowerConsentedManifestJson);

        await AssertPassedTheCapabilityGate(
            () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(actorId, repoId, Request(ack: true), CancellationToken.None));
    }

    [Fact]
    public async Task An_install_already_covered_by_recorded_consent_passes_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease();
        SeedConsentedGrant(PrivilegedManifestJson);

        await AssertPassedTheCapabilityGate(
            () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(actorId, repoId, Request(ack: false), CancellationToken.None));
    }

    [Fact]
    public async Task An_update_that_widens_beyond_recorded_consent_is_refused_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease();
        SeedConsentedGrant(NarrowerConsentedManifestJson);

        var act = () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(actorId, repoId, Request(ack: true), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("privileged-install");
    }

    private static readonly string OperatorNetworkManifestJson = PrivilegedManifestJson.Replace(
        "\"health\": { \"mode\": \"adapter-session\" },",
        """
        "network": { "attachments": [ { "parameter": "net.iot" } ] },
            "parameters": [ { "name": "net.iot", "type": "networkAttachment" } ],
            "health": { "mode": "adapter-session" },
        """.Trim(),
        StringComparison.Ordinal);

    private static Dictionary<string, string?> OnNetworks(string attachments) => new(StringComparer.Ordinal)
    {
        [Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkModeParameter] =
            Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
        [Reeve.Workloads.Domain.Network.WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = attachments,
    };

    private static InstallPluginFromRepositoryRequest RequestOnNetworks(string attachments) =>
        new(Version, "My Plugin", WorkloadConsentAcknowledged: false, DeploymentParameters: OnNetworks(attachments));

    [Fact]
    public async Task An_update_on_the_consented_networks_passes_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease(OperatorNetworkManifestJson);
        SeedConsentedGrant(OperatorNetworkManifestJson, consentedParameters: OnNetworks("lan-a"));

        await AssertPassedTheCapabilityGate(() => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, RequestOnNetworks("lan-a"), CancellationToken.None));
    }

    [Fact]
    public async Task An_update_onto_other_networks_is_refused_while_privileged_install_is_switched_off()
    {
        SeedPrivilegedRelease(OperatorNetworkManifestJson);
        SeedConsentedGrant(OperatorNetworkManifestJson, consentedParameters: OnNetworks("lan-a"));

        var act = () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, RequestOnNetworks("lan-b"), CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("privileged-install");
    }

    [Fact]
    public async Task A_reinstall_onto_the_same_names_is_covered_and_asks_nothing()
    {
        SeedPrivilegedRelease(OperatorNetworkManifestJson);
        SeedConsentedGrant(OperatorNetworkManifestJson, consentedParameters: OnNetworks("lan-a"));
        attachmentEnumeration.ListAsync(Arg.Any<CancellationToken>()).Returns(
            new Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkAttachmentListResponse
            {
                Provider = KubernetesProvider.Descriptor.Id,
                Items = [new Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkAttachmentDto { Name = "lan-a" }],
            });
        attachmentEvaluator.EvaluateAsync(
                Arg.Any<Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluation
            {
                Checks = [Reeve.Workloads.Abstractions.Providers.PreflightCheck.Pass(
                    Reeve.Workloads.Abstractions.Network.NetworkAttachmentCheckIds.Exists, "present")],
            });

        var thrown = await Record.ExceptionAsync(() => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, RequestOnNetworks("lan-a"), CancellationToken.None));

        await attachmentEvaluator.Received(1).EvaluateAsync(
            Arg.Any<Reeve.Workloads.Abstractions.Network.NetworkAttachmentEvaluationRequest>(), Arg.Any<CancellationToken>());
        thrown.Should().NotBeOfType<Reeve.Application.Configuration.CapabilitySwitchedOffException>(
            "the names were consented, so nothing new is being approved");
        (thrown as PluginInstallFailedException)?.Reason.Should()
            .NotBe("workload_consent_required").And.NotBe(PluginRepositoryService.NetworkAttachmentRefusedReason);
    }

    private Guid SeedDeployedInstance(DateTimeOffset createdAtUtc, IReadOnlyDictionary<string, string?>? resolvedParameters)
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, PluginTypeId, "My Plugin", isEnabled: true, createdAtUtc));
        db.SaveChanges();
        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> rows = [];
        if (resolvedParameters is not null)
        {
            var row = Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance.Create(
                Guid.NewGuid(), instanceId, PluginTypeId, "adapter", createdAtUtc);
            row.SetResolvedParameters(resolvedParameters, createdAtUtc);
            rows = [row];
        }
        workloadRows.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Task.FromResult(rows));
        return instanceId;
    }

    private void SeedInstalledOperatorNetworkRelease(bool recordedNames = true)
    {
        SeedPrivilegedRelease(OperatorNetworkManifestJson);
        SeedConsentedGrant(OperatorNetworkManifestJson, consentedParameters: OnNetworks("lan-a"), recordedNames: recordedNames);
        db.PluginInstallations.Add(new PluginInstallation(repoId, PluginTypeId, "0.9.0", actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    [Fact]
    public async Task An_update_approved_with_no_networks_given_is_covered_on_the_networks_its_instance_runs_on()
    {
        SeedInstalledOperatorNetworkRelease();
        var instanceId = SeedDeployedInstance(DateTimeOffset.UnixEpoch, OnNetworks("lan-a"));

        await AssertPassedTheCapabilityGate(() => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, Request(ack: true) with { InstanceId = instanceId }, CancellationToken.None));
    }

    [Fact]
    public async Task An_update_approved_with_no_networks_given_over_a_consent_without_names_is_refused_while_privileged_install_is_switched_off()
    {
        SeedInstalledOperatorNetworkRelease(recordedNames: false);
        var instanceId = SeedDeployedInstance(DateTimeOffset.UnixEpoch, OnNetworks("lan-a"));

        var act = () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, Request(ack: true) with { InstanceId = instanceId }, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("privileged-install");
    }

    [Fact]
    public async Task An_update_moving_a_deployed_instance_onto_other_networks_is_refused_while_privileged_install_is_switched_off()
    {
        SeedInstalledOperatorNetworkRelease();
        var instanceId = SeedDeployedInstance(DateTimeOffset.UnixEpoch, OnNetworks("lan-a"));

        var act = () => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, RequestOnNetworks("lan-b") with { WorkloadConsentAcknowledged = true, InstanceId = instanceId }, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<Reeve.Application.Configuration.CapabilitySwitchedOffException>();
        thrown.Which.Capability.Should().Be("privileged-install");
    }

    [Fact]
    public async Task An_update_staged_from_the_fallback_instance_is_judged_on_its_networks_not_the_request()
    {
        SeedInstalledOperatorNetworkRelease();
        var instanceId = SeedDeployedInstance(DateTimeOffset.UnixEpoch, resolvedParameters: null);
        SeedDeployedInstance(DateTimeOffset.UnixEpoch.AddSeconds(1), OnNetworks("lan-a"));

        await AssertPassedTheCapabilityGate(() => CreateService(PrivilegedInstallSwitchedOff).InstallAsync(
            actorId, repoId, RequestOnNetworks("lan-b") with { WorkloadConsentAcknowledged = true, InstanceId = instanceId }, CancellationToken.None));
    }
}
