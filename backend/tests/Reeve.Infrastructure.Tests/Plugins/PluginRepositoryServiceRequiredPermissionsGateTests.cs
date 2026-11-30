using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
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
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceRequiredPermissionsGateTests : IDisposable
{
    private const string PluginTypeId = "my-plugin";
    private const string Version = "1.0.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{Version}}",
      "displayName": "My Plugin",
      "dllAssetName": "MyPlugin.dll",
      "sha256": "{{Sha256}}",
      "permissions": [
        "devices.read",
        { "code": "devices.control", "required": true }
      ]
    }
    """;

    public PluginRepositoryServiceRequiredPermissionsGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"required-perms-{Guid.NewGuid()}")
            .Options;
        db = new ReeveDbContext(options);
    }

    public void Dispose() => db.Dispose();

    private void SeedRelease()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "My Plugin", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, Version, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{Version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions
        {
            AllowedHosts = [OciHost],
        }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var settingsStore = Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(
            db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            audit,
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
            oci,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IWasmHotInstaller>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
                Options.Create(new PluginsOptions()),
                Options.Create(new Reeve.Infrastructure.Plugins.OAuth.PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>())),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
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
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private static InstallPluginFromRepositoryRequest Request(IReadOnlyList<string>? granted) =>
        new(Version, "My Plugin", GrantedPermissions: granted);

    [Fact]
    public async Task Granting_NOTHING_when_a_permission_is_required_is_refused()
    {
        SeedRelease();

        var act = () => CreateService().InstallAsync(actorId, repoId, Request([]), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginRequiredPermissionsMissingException>(
            "the manifest declares devices.control required and the grant withholds it");
        ex.Which.MissingCodes.Should().Equal("devices.control");
        ex.Which.Reason.Should().Be("required_permissions_missing");
    }

    [Fact]
    public async Task Granting_only_the_OPTIONAL_code_is_refused()
    {
        SeedRelease();

        var act = () => CreateService().InstallAsync(
            actorId, repoId, Request(["devices.read"]), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginRequiredPermissionsMissingException>();
        ex.Which.MissingCodes.Should().Equal("devices.control");
    }

    [Fact]
    public async Task A_refusal_happens_before_ANY_artifact_IO()
    {
        SeedRelease();

        await Record.ExceptionAsync(
            () => CreateService().InstallAsync(actorId, repoId, Request([]), CancellationToken.None));

        oci.ReceivedCalls().Should().BeEmpty(
            "the gate is sited before any network or disk IO — a refused install must not have reached for the artifact");
        db.PluginInstances.Count().Should().Be(0);
        db.PluginGrants.Count().Should().Be(0);
    }

    [Fact]
    public async Task A_refusal_writes_an_audit_row_naming_the_reason()
    {
        SeedRelease();

        await Record.ExceptionAsync(
            () => CreateService().InstallAsync(actorId, repoId, Request([]), CancellationToken.None));

        await audit.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.install.forbidden"
                && AuditMetadataReader.Reason(e) == "required_permissions_missing"
                && (AuditMetadataReader.Field(e, "missing") ?? "").Contains("devices.control")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Granting_the_full_requested_set_by_default_is_NOT_refused()
    {
        SeedRelease();

        var thrown = await Record.ExceptionAsync(
            () => CreateService().InstallAsync(actorId, repoId, Request(null), CancellationToken.None));

        thrown.Should().NotBeOfType<PluginRequiredPermissionsMissingException>(
            "a null grant means the FULL requested set, which always contains every required code");
    }

    [Fact]
    public async Task Granting_the_required_code_but_not_the_optional_one_is_NOT_refused()
    {
        SeedRelease();

        var thrown = await Record.ExceptionAsync(
            () => CreateService().InstallAsync(
                actorId, repoId, Request(["devices.control"]), CancellationToken.None));

        thrown.Should().NotBeOfType<PluginRequiredPermissionsMissingException>(
            "only the REQUIRED code is enforced; declining an optional one stays the operator's call");
    }

    [Fact]
    public async Task An_UPDATE_whose_carried_grant_lacks_the_required_code_is_refused()
    {
        SeedRelease();
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, ["devices.read"], [], [], DateTimeOffset.UnixEpoch, installedVersion: "0.9.0"));
        db.SaveChanges();

        var act = () => CreateService().InstallAsync(
            actorId, repoId, Request(["devices.read"]), CancellationToken.None);

        var ex = await act.Should().ThrowAsync<PluginRequiredPermissionsMissingException>();
        ex.Which.MissingCodes.Should().Equal("devices.control");
    }

    private const string CandidateVersion = "1.1.0";

    private void SeedCandidateRelease() =>
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, CandidateVersion, DateTimeOffset.UnixEpoch,
            ManifestJson.Replace($"\"version\": \"{Version}\"", $"\"version\": \"{CandidateVersion}\"", StringComparison.Ordinal),
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{CandidateVersion}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));

    private Guid SeedSubscribedInstance(string[] grantedCodes)
    {
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "My Plugin", isEnabled: true, DateTimeOffset.UnixEpoch));
        SeedSubscribedType(grantedCodes);
        return instanceId;
    }

    private void SeedSubscribedType(string[] grantedCodes)
    {
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, grantedCodes, [], [], DateTimeOffset.UnixEpoch, installedVersion: Version));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, Version,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        SeedCandidateRelease();
        db.SaveChanges();
    }

    [Fact]
    public async Task A_subscription_whose_type_has_no_instance_is_still_evaluated()
    {
        SeedRelease();
        SeedSubscribedType(grantedCodes: ["devices.read"]);
        db.PluginInstances.Should().BeEmpty("the point of the fixture: installed, with no instance");

        await Record.ExceptionAsync(
            () => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));

        db.PluginAutoUpdateSubscriptions.Single().PendingApprovalVersion.Should().Be(CandidateVersion,
            "the pass reached the candidate and parked it, rather than skipping the row for want of an instance");
    }

    [Fact]
    public async Task An_auto_update_that_cannot_proceed_PARKS_and_does_not_throw()
    {
        SeedRelease();
        SeedSubscribedInstance(grantedCodes: ["devices.read"]);

        var thrown = await Record.ExceptionAsync(
            () => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));

        thrown.Should().BeNull("an unattended loop must PARK, never throw — a throw would repeat forever");

        var sub = db.PluginAutoUpdateSubscriptions.Single();
        sub.PendingApprovalVersion.Should().Be(CandidateVersion, "the version is held for the operator to approve");
        oci.ReceivedCalls().Should().BeEmpty("a parked update must not have downloaded anything");
    }

    [Fact]
    public async Task An_auto_update_whose_grant_satisfies_the_required_set_is_not_parked_FOR_PERMISSIONS()
    {
        SeedRelease();
        SeedSubscribedInstance(grantedCodes: ["devices.read", "devices.control"]);

        await Record.ExceptionAsync(
            () => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None));

        var sub = db.PluginAutoUpdateSubscriptions.Single();
        (sub.PendingApprovalAnomaliesJson ?? string.Empty).Should().NotContain(
            "required_permissions_missing",
            "the grant holds every required code, so the permission gate has no business parking this");
    }
}
