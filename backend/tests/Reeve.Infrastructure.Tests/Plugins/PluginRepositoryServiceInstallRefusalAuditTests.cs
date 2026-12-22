using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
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
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Tests.Shared;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceInstallRefusalAuditTests : IDisposable
{
    private const string PluginTypeId = "acme-agent";
    private const string Version = "1.0.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly List<AuditEntry> audits = [];
    private readonly IAuditWriter auditWriter = Substitute.For<IAuditWriter>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly Guid releaseId = Guid.NewGuid();

    public PluginRepositoryServiceInstallRefusalAuditTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        TestPoolRows.AddDefault(db);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(
                new[] { PermissionCodes.IntegrationsManage, PermissionCodes.WorkloadsApprove }));
        auditWriter.WriteAsync(Arg.Do<AuditEntry>(audits.Add), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
    }

    public void Dispose() => db.Dispose();

    private static string Manifest(string pluginTypeId = PluginTypeId, string dllAssetName = "AcmeAgent.dll") => $$"""
    {
      "pluginTypeId": "{{pluginTypeId}}",
      "version": "{{Version}}",
      "displayName": "Acme Agent",
      "minSdkVersion": "1.0.0",
      "dllAssetName": "{{dllAssetName}}",
      "declared": {{PluginFixtureEntry.DeclaredSection}},
      "sha256": "{{Sha256}}"
    }
    """;

    private void SeedRelease(string manifestJson, string assetHost = OciHost)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "Acme Agent", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            releaseId, repoId, Version, DateTimeOffset.UnixEpoch, manifestJson,
            $"{assetHost}/reeve-plugin-{PluginTypeId}:{Version}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private async Task<PluginInstallFailedException> RefusedInstallAsync(Guid? instanceId = null)
    {
        var request = new InstallPluginFromRepositoryRequest(Version, "Acme Agent", InstanceId: instanceId);
        var act = () => CreateService().InstallAsync(actorId, repoId, request, cancellationToken: CancellationToken.None);
        var refusal = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;

        (await db.PluginInstallations.CountAsync()).Should().Be(0, "a refused install leaves no installation record");
        (await db.PluginGrants.CountAsync()).Should().Be(0, "a refused install grants nothing");
        return refusal;
    }

    private void AuditTrailEndsWithFailure(string expectedMetadataJson)
    {
        audits[^1].Action.Should().Be("plugin.install.failed");
        var failure = audits[^1];
        failure.ActorUserId.Should().Be(actorId);
        failure.EntityType.Should().Be("PluginRepositoryRelease");
        failure.EntityId.Should().Be(releaseId);
        JsonSerializer.Serialize(failure.Metadata).Should().Be(expectedMetadataJson);
    }

    private static string Slug => $"{OciHost}/reeve-plugin-{PluginTypeId}";

    [Fact]
    public async Task A_release_served_from_a_registry_off_the_allowlist_is_refused_as_an_untrusted_host()
    {
        SeedRelease(Manifest(), assetHost: "elsewhere.example");

        var refusal = await RefusedInstallAsync();

        refusal.Reason.Should().Be("untrusted_host");
        AuditTrailEndsWithFailure($$"""{"Slug":"{{Slug}}","Version":"{{Version}}","reason":"untrusted_host"}""");
    }

    [Fact]
    public async Task A_release_whose_entry_asset_name_breaks_the_pattern_is_refused()
    {
        SeedRelease(Manifest(dllAssetName: "Acme Agent.dll"));

        var refusal = await RefusedInstallAsync();

        refusal.Reason.Should().Be("invalid_asset_name");
        AuditTrailEndsWithFailure($$"""{"Slug":"{{Slug}}","Version":"{{Version}}","reason":"invalid_asset_name"}""");
    }

    [Theory]
    [InlineData("types", "reserved_plugin_type_id")]
    [InlineData("acme/agent", "unroutable_plugin_type_id")]
    [InlineData("acme:agent", "reserved_storage_namespace")]
    [InlineData("Acme-Agent", "non_canonical_plugin_type_id")]
    public async Task A_release_whose_plugin_type_id_cannot_be_hosted_is_refused(string pluginTypeId, string reason)
    {
        SeedRelease(Manifest(pluginTypeId: pluginTypeId));

        var refusal = await RefusedInstallAsync();

        refusal.Reason.Should().Be(reason);
        AuditTrailEndsWithFailure(
            $$"""{"Slug":"{{Slug}}","Version":"{{Version}}","reason":"{{reason}}","PluginTypeId":"{{pluginTypeId}}"}""");
    }

    [Fact]
    public async Task A_release_whose_plugin_type_id_has_upper_case_is_refused_naming_the_canonical_form()
    {
        SeedRelease(Manifest(pluginTypeId: "Acme-Agent"));

        var refusal = await RefusedInstallAsync();

        refusal.Reason.Should().Be("non_canonical_plugin_type_id");
        refusal.Message.Should().Contain("'Acme-Agent'").And.Contain("'acme-agent'");
    }

    [Fact]
    public async Task A_release_whose_plugin_type_id_is_padded_is_refused()
    {
        SeedRelease(Manifest(pluginTypeId: " " + PluginTypeId + " "));

        var refusal = await RefusedInstallAsync();

        refusal.Reason.Should().Be("padded_plugin_type_id");
        AuditTrailEndsWithFailure(
            $$"""{"Slug":"{{Slug}}","Version":"{{Version}}","reason":"padded_plugin_type_id","PluginTypeId":"{{PluginTypeId}}"}""");
    }

    [Fact]
    public async Task An_install_naming_an_instance_of_another_plugin_type_is_refused()
    {
        var otherInstance = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(otherInstance, "other-type", "Other", true, DateTimeOffset.UnixEpoch));
        SeedRelease(Manifest());

        var refusal = await RefusedInstallAsync(otherInstance);

        refusal.Reason.Should().Be("instance_not_found");
        AuditTrailEndsWithFailure(
            $$"""{"Slug":"{{Slug}}","Version":"{{Version}}","reason":"instance_not_found","requestedInstanceId":"{{otherInstance}}"}""");
    }

    [Fact]
    public async Task An_install_of_an_installed_type_that_names_no_instance_is_refused()
    {
        var existing = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(existing, PluginTypeId, "Acme", true, DateTimeOffset.UnixEpoch));
        SeedRelease(Manifest());

        var refusal = await RefusedInstallAsync();

        refusal.Reason.Should().Be(PluginInstallFailedException.InstanceNotNamedReason);
        AuditTrailEndsWithFailure(
            $$"""{"Slug":"{{Slug}}","Version":"{{Version}}","reason":"instance_not_named","existingInstanceIds":["{{existing}}"]}""");
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions());
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = [OciHost] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db),
            authz,
            auditWriter,
            Substitute.For<IPluginInstanceManager>(),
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
            Substitute.For<IPluginSensitiveConfigMigrationRunner>(),
            Substitute.For<INativePluginTypeRegistrar>(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<IHostBuildConsensus>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            typeActivationGate: new PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new PluginInstallInFlight(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: Substitute.For<ITrustedKeysRevalidationSignal>(),
            indexesConfig: Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All,
            providerSwitchGate: Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
