using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
using Reeve.PluginAbstractions;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceAutoUpdateHostConsentTests : IDisposable
{
    private const string PluginTypeId = "rtsp-camera";
    private const string InstalledVersion = "1.0.0";
    private const string CandidateVersion = "1.1.0";
    private const string Sha256 = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";
    private const string OnvifHost = "config:OnvifHost:host";

    private readonly ReeveDbContext db;
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid systemAdministratorId;
    private readonly Guid repoId = Guid.NewGuid();
    private readonly DirectoryInfo pluginsRoot = Directory.CreateTempSubdirectory("reeve-host-consent-");
    private readonly WarningLogger<PluginRepositoryService> sweepLog = new();

    public PluginRepositoryServiceAutoUpdateHostConsentTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"autoupdate-host-consent-{Guid.NewGuid()}")
            .Options);
        systemAdministratorId = SystemAdministratorSeed.Add(db);
    }

    public void Dispose()
    {
        db.Dispose();
        pluginsRoot.Delete(recursive: true);
    }

    private static string ManifestFor(string version, string hosts, string dll = "RtspCamera.dll", bool requiresControl = false) => $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{version}}",
      "displayName": "RTSP camera",
      "dllAssetName": "{{dll}}",
      "sha256": "{{Sha256}}",
      "minBackendVersion": "1.0.0",
      "permissions": ["devices.read", "http.outbound"{{(requiresControl ? ", { \"code\": \"devices.control\", \"required\": true }" : "")}}],
      "hosts": [{{string.Join(",", Split(hosts).Select(h => $"\"{h}\""))}}]
    }
    """;

    private static string[] Split(string hosts) => hosts.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private void SeedInstalledType(
        string installedHosts, string? grantedHosts, string candidateHosts, string candidateDll = "RtspCamera.dll",
        bool installed = true, string? snapshotHosts = null, bool candidateRequiresControl = false)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "RTSP camera", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, InstalledVersion, DateTimeOffset.UnixEpoch, ManifestFor(InstalledVersion, installedHosts),
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{InstalledVersion}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, CandidateVersion, DateTimeOffset.UnixEpoch, ManifestFor(CandidateVersion, candidateHosts, candidateDll, candidateRequiresControl),
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{CandidateVersion}", Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        if (grantedHosts is not null)
            db.PluginGrants.Add(new PluginGrant(
                repoId, PluginTypeId, ["devices.read", "http.outbound"], [], Split(grantedHosts), DateTimeOffset.UnixEpoch,
                installedVersion: InstalledVersion));
        if (installed)
        {
            var installation = new PluginInstallation(repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch);
            if (snapshotHosts is not null)
                installation.SetArtifactSnapshot(Sha256, ManifestFor(InstalledVersion, snapshotHosts));
            db.PluginInstallations.Add(installation);
        }
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.SaveChanges();

        var installedDir = Directory.CreateDirectory(
            Path.Combine(pluginsRoot.FullName, repoId.ToString("D"), InstalledVersion));
        File.WriteAllText(Path.Combine(installedDir.FullName, InstalledPluginManifest.FileName),
            ManifestFor(InstalledVersion, installedHosts));
    }

    private Task RunSweepAsync() => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

    private PluginMarketplaceService Marketplace(IPluginRepositoryService? repositoryService = null) =>
        new(db, Substitute.For<IAuthorizationService>(), audit, new FixedClock(DateTimeOffset.UnixEpoch),
            repositoryService ?? Substitute.For<IPluginRepositoryService>(),
            NullLogger<PluginMarketplaceService>.Instance, Substitute.For<IActivePluginUpdates>(), null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

    private async Task<IReadOnlyList<string>> HeldCodesAsync()
    {
        var dto = await Marketplace().GetAutoUpdateSubscriptionAsync(actorId, PluginTypeId, CancellationToken.None);
        dto!.PendingApprovalVersion.Should().Be(CandidateVersion);
        return dto.PendingApprovalAnomalies!.Select(a => a.Code).ToList();
    }

    [Theory]
    [InlineData("*", "*", OnvifHost, true)]
    [InlineData("cloud.example.com", "cloud.example.com", OnvifHost, true)]
    [InlineData(OnvifHost, OnvifHost, "config:OnvifHost:url", true)]
    [InlineData(OnvifHost, OnvifHost, "config:CameraAddress:host", true)]
    [InlineData("api.example.com", "api.example.com", "api.example.com,accounts.example.com", true)]
    [InlineData(OnvifHost, OnvifHost, OnvifHost, false)]
    [InlineData("*", "*", "*", false)]
    [InlineData("api.example.com,accounts.example.com", "api.example.com", "api.example.com,accounts.example.com", false)]
    [InlineData("api.example.com,accounts.example.com", "api.example.com,accounts.example.com", "api.example.com", false)]
    public async Task An_auto_update_holds_a_release_that_requests_hosts_the_installed_release_did_not(
        string installed, string granted, string requested, bool holds)
    {
        SeedInstalledType(installed, granted, requested);

        await RunSweepAsync();

        if (holds)
        {
            (await HeldCodesAsync()).Should().Equal(PluginAnomalyCodes.HostsChanged);
        }
        else
        {
            db.PluginAutoUpdateSubscriptions.Single().PendingApprovalVersion.Should()
                .BeNull("a release asking for no host its installed release did not ask for is applied unattended");
            await audit.Received().WriteAsync(
                Arg.Is<AuditEntry>(e => e.Action == "plugin.install.started"), Arg.Any<CancellationToken>());
            await audit.DidNotReceive().WriteAsync(
                Arg.Is<AuditEntry>(e => AuditMetadataReader.Reason(e) == "invalid_manifest"), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task An_auto_update_installs_as_the_system_administrator_once_the_repository_creator_lost_integrations_manage()
    {
        authz.EnsurePermissionAsync(actorId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException("demoted")));
        SeedInstalledType("*", "*", "*");

        await RunSweepAsync();

        await audit.Received().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.install.started" && e.ActorUserId == systemAdministratorId),
            Arg.Any<CancellationToken>());
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => AuditMetadataReader.Reason(e) == "auto_update_error"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_install_audit_rows_of_an_auto_update_are_written_as_an_auto_update()
    {
        var written = new List<(string Action, bool AutoUpdate)>();
        audit.When(a => a.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(call => written.Add((call.Arg<AuditEntry>().Action, Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.IsActive)));
        SeedInstalledType("*", "*", "*");

        await RunSweepAsync();

        var installRows = written.Where(row => row.Action.StartsWith("plugin.install.", StringComparison.Ordinal)
            || row.Action == "plugin.permissions.granted").ToList();
        installRows.Should().Contain(row => row.Action == "plugin.install.started");
        installRows.Should().NotBeEmpty().And.OnlyContain(row => row.AutoUpdate);
        Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.IsActive.Should().BeFalse();
    }

    [Fact]
    public async Task A_host_hold_audit_carries_no_required_permission_fields()
    {
        SeedInstalledType("*", "*", OnvifHost);

        await RunSweepAsync();

        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"
                && AuditMetadataReader.Field(e, "reason") == null
                && AuditMetadataReader.Field(e, "missing") == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_installed_artifact_snapshot_is_the_baseline_before_the_release_row()
    {
        SeedInstalledType("api.example.com", "api.example.com", "api.example.com,accounts.example.com",
            snapshotHosts: "api.example.com,accounts.example.com");

        await RunSweepAsync();

        db.PluginAutoUpdateSubscriptions.Single().PendingApprovalVersion.Should().BeNull();
        sweepLog.Warnings.Should().NotContain(w => w.Contains("current grant"));
    }

    [Fact]
    public async Task Without_an_installed_manifest_the_grant_is_the_baseline_and_a_warning_says_so()
    {
        SeedInstalledType("api.example.com,accounts.example.com", "api.example.com", "api.example.com,accounts.example.com",
            installed: false);

        await RunSweepAsync();

        (await HeldCodesAsync()).Should().Contain(PluginAnomalyCodes.HostsChanged);
        sweepLog.Warnings.Should().ContainSingle(w => w.Contains(PluginTypeId) && w.Contains("current grant"));
    }

    [Fact]
    public async Task A_missing_required_permission_and_a_host_change_are_one_hold_naming_both()
    {
        SeedInstalledType("*", "*", OnvifHost, candidateRequiresControl: true);

        await RunSweepAsync();

        (await HeldCodesAsync()).Should().BeEquivalentTo(
            [PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason, PluginAnomalyCodes.HostsChanged]);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"
                && AuditMetadataReader.Reason(e) == PluginRequiredPermissionsMissingException.RequiredPermissionsMissingReason),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_host_change_held_with_another_anomaly_is_one_hold_naming_both_and_audited_once()
    {
        SeedInstalledType("*", "*", OnvifHost, candidateDll: "Renamed.dll");

        await RunSweepAsync();
        await RunSweepAsync();

        (await HeldCodesAsync()).Should().BeEquivalentTo([PluginAnomalyCodes.DllNameChanged, PluginAnomalyCodes.HostsChanged]);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Approving_a_host_change_grants_the_new_hosts_and_keeps_a_withheld_one_withheld()
    {
        SeedInstalledType("api.example.com,accounts.example.com", "api.example.com", "api.example.com,accounts.example.com," + OnvifHost);
        await RunSweepAsync();
        (await HeldCodesAsync()).Should().Equal(PluginAnomalyCodes.HostsChanged);

        (await ApprovedHostsAsync()).Should().BeEquivalentTo(["api.example.com", OnvifHost]);
    }

    [Theory]
    [InlineData("api.example.com", true, new[] { "api.example.com", OnvifHost })]
    [InlineData(null, true, new[] { OnvifHost })]
    [InlineData("api.example.com", false, new[] { "api.example.com" })]
    [InlineData(null, false, new string[0])]
    public async Task Approving_adds_only_the_hosts_a_host_change_hold_named_to_the_current_grant(
        string? granted, bool heldForHosts, string[] expected)
    {
        SeedInstalledType("api.example.com", granted, "api.example.com," + OnvifHost);
        if (heldForHosts)
        {
            await RunSweepAsync();
            (await HeldCodesAsync()).Should().Equal(PluginAnomalyCodes.HostsChanged);
        }
        else
        {
            db.PluginAutoUpdateSubscriptions.Single().SetPendingApproval(CandidateVersion,
                System.Text.Json.JsonSerializer.Serialize(new[] { new { Code = PluginAnomalyCodes.DllNameChanged } }),
                DateTimeOffset.UnixEpoch);
            db.SaveChanges();
        }

        (await ApprovedHostsAsync()).Should().BeEquivalentTo(expected);
    }

    private async Task<IReadOnlyList<string>?> ApprovedHostsAsync()
    {
        var repositoryService = Substitute.For<IPluginRepositoryService>();
        InstallPluginFromRepositoryRequest? approved = null;
        repositoryService.InstallAsync(actorId, repoId, Arg.Do<InstallPluginFromRepositoryRequest>(r => approved = r), Arg.Any<CancellationToken>())
            .Returns(new InstallPluginFromRepositoryResponse(PluginTypeId, CandidateVersion, "/p"));

        await Marketplace(repositoryService).ApproveAutoUpdateAsync(actorId, PluginTypeId, CandidateVersion, CancellationToken.None);

        return approved!.GrantedHosts;
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { PluginsDirectory = pluginsRoot.FullName });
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
            Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>(),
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
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            sweepLog,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            typeActivationGate: new PluginTypeActivationGate(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private sealed class WarningLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
