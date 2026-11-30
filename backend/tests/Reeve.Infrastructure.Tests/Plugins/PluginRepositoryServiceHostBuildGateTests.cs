using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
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
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceHostBuildGateTests : IDisposable
{
    private const string PluginTypeId = "host-build-agent";
    private const string OldVersion = "1.0.0";
    private const string NewVersion = "1.1.0";
    private const string DllAssetName = "HostBuildAgent.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";
    private const string Split = "The live replicas run different host builds: this one runs 3.10.0, reeve-1 on 3.9.0.";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IHostBuildConsensus hostBuilds = Substitute.For<IHostBuildConsensus>();
    private readonly IOwnershipCoordinationMode coordination = Substitute.For<IOwnershipCoordinationMode>();
    private IPluginRollFleetGate rollFleet = null!;
    private readonly IWorkloadInstanceRepository workloadInstanceRepository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();
    private readonly string pluginsRoot;

    private static string ManifestJson(string version, bool withDeployment) => withDeployment
        ? $$"""
        {
          "pluginTypeId": "{{PluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Host Build Agent",
          "dllAssetName": "{{DllAssetName}}",
          "sha256": "{{LayerDigest}}",
          "deployment": {
            "schemaVersion": 1,
            "workloads": [
              {
                "id": "agent",
                "displayName": "Agent",
                "image": { "ref": "registry.example.com/host-build/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
                "kind": "service",
                "health": { "mode": "container" },
                "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
              }
            ]
          }
        }
        """
        : $$"""
        {
          "pluginTypeId": "{{PluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Host Build Agent",
          "dllAssetName": "{{DllAssetName}}",
          "sha256": "{{LayerDigest}}"
        }
        """;

    public PluginRepositoryServiceHostBuildGateTests()
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        db = new ReeveDbContext(options);
        coordination.IsClustered.Returns(true);
        UseFleetSize(2);

        pluginsRoot = Path.Combine(Path.GetTempPath(), "reeve-host-build-gate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pluginsRoot);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));

        workloadInstanceRepository.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(Array.Empty<WorkloadInstance>()));
    }

    public void Dispose()
    {
        db.Dispose();
        try { Directory.Delete(pluginsRoot, recursive: true); } catch (IOException) { }
    }

    private static byte[] BuildTarWithRealAssembly()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var realAssemblyPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithDuplicateId",
            "bin", config, TestBuildOutput.FixtureTargetFramework, "PluginWithDuplicateId.dll"));
        using var output = new MemoryStream();
        using (var writer = new TarWriter(output, leaveOpen: true))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, DllAssetName);
            using var dll = File.OpenRead(realAssemblyPath);
            entry.DataStream = dll;
            writer.WriteEntry(entry);
        }
        return output.ToArray();
    }

    private void Seed(bool installed = true, bool withDeployment = true, string installedVersion = OldVersion)
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugins/{PluginTypeId}", "Host Build Agent", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        foreach (var version in new[] { OldVersion, NewVersion })
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, version, DateTimeOffset.UnixEpoch, ManifestJson(version, withDeployment),
                $"{OciHost}/reeve-plugins/{PluginTypeId}:{version}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));
        }

        if (installed)
        {
            db.PluginInstallations.Add(new PluginInstallation(
                repoId, PluginTypeId, installedVersion, actorId, DateTimeOffset.UnixEpoch));
        }

        db.SaveChanges();
    }

    private void UseFleetSize(int? size) => rollFleet = new PluginRollFleetConfiguration(
        Options.Create(new PluginRollOptions { FleetSize = size }), coordination, NullLogger<PluginRollFleetConfiguration>.Instance);

    private void Fleet(string? split, bool isReadFault = false)
        => hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(split is null ? null : new HostBuildSplit(split, isReadFault)));

    private ValueTask<Exception?> InstallAsync(string version = NewVersion) => Record.ExceptionAsync(
        () => CreateService().InstallAsync(
            actorId, repoId,
            new InstallPluginFromRepositoryRequest(version, "Host Build Agent", AcknowledgedAnomalies: new[] { "unsigned_install" }),
            CancellationToken.None));

    private Task Pulled() => ociClient.Received().PullBlobAsync(
        Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>());

    [Fact]
    public async Task An_update_across_two_host_builds_is_refused_before_anything_is_downloaded_or_written()
    {
        Seed();
        Fleet(Split);

        var thrown = await InstallAsync();

        var refusal = thrown.Should().BeOfType<PluginInstallFailedException>().Subject;
        refusal.Reason.Should().Be(PluginInstallFailedException.HostBuildsMixedReason);
        refusal.Message.Should().StartWith(Split).And.Contain("Nothing was changed");
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        (await db.PluginInstallations.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be(OldVersion);
        (await db.PluginGrants.AsNoTracking().AnyAsync()).Should().BeFalse();
        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"
                && System.Text.Json.JsonSerializer.Serialize(e.Metadata, (System.Text.Json.JsonSerializerOptions?)null).Contains("\"reason\":\"host_builds_mixed\"")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_host_build_gate_refuses_before_the_later_gates()
    {
        Seed();
        var candidate = await db.PluginRepositoryReleases.SingleAsync(r => r.Version == NewVersion);
        db.Entry(candidate).Property(nameof(PluginRepositoryRelease.ManifestJson)).CurrentValue =
            ManifestJson(NewVersion, withDeployment: true).Replace(
                "\"ref\": \"registry.example.com/host-build/agent\", \"digest\": \"sha256:0000000000000000000000000000000000000000000000000000000000000000\"",
                "\"component\": \"discovery-host\"");
        await db.SaveChangesAsync();
        candidate.ManifestJson.Should().Contain("\"component\"", "the later gate must have something to refuse");
        Fleet(Split);

        var thrown = await InstallAsync();

        thrown.Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginInstallFailedException.HostBuildsMixedReason);
    }

    [Fact]
    public async Task The_install_gate_refuses_on_a_consensus_read_fault()
    {
        Seed();
        Fleet("The host builds of the live replicas could not be read.", isReadFault: true);

        var thrown = await InstallAsync();

        thrown.Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginInstallFailedException.HostBuildsMixedReason);
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        (await db.PluginInstallations.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be(OldVersion);
    }

    [Fact]
    public async Task The_install_gate_reports_unconfirmed_membership_when_this_replica_is_missing()
    {
        Seed();
        hostBuilds.FindSplitAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<HostBuildSplit?>(
            new HostBuildSplit("Live membership does not include this replica.", IsReadFault: true, IsMissingSelf: true)));

        var thrown = await InstallAsync();

        var refusal = thrown.Should().BeOfType<PluginInstallFailedException>().Subject;
        refusal.Reason.Should().Be(PluginInstallFailedException.HostMembershipUnconfirmedReason);
        refusal.Message.Should().Contain("Retry after this replica appears in live membership")
            .And.NotContain("host rollout finishes");
        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"
                && System.Text.Json.JsonSerializer.Serialize(e.Metadata, (System.Text.Json.JsonSerializerOptions?)null)
                    .Contains("\"reason\":\"host_membership_unconfirmed\"")),
            Arg.Any<CancellationToken>());
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task The_same_update_on_one_host_build_passes_the_gate()
    {
        Seed();
        Fleet(null);

        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.HostBuildsMixedReason);
        await hostBuilds.Received(1).FindSplitAsync(Arg.Any<CancellationToken>());
        await Pulled();
    }

    [Fact]
    public async Task A_fresh_install_is_not_a_walk_and_is_not_refused()
    {
        Seed(installed: false);
        Fleet(Split);

        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.HostBuildsMixedReason);
        await Pulled();
    }

    [Fact]
    public async Task An_update_of_a_plugin_without_workloads_is_not_refused()
    {
        Seed(withDeployment: false);
        Fleet(Split);

        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.HostBuildsMixedReason);
        await Pulled();
    }

    [Fact]
    public async Task A_reinstall_of_the_installed_version_is_not_refused()
    {
        Seed(installedVersion: NewVersion);
        Fleet(Split);

        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.HostBuildsMixedReason);
        await Pulled();
    }

    [Fact]
    public async Task A_clustered_host_without_a_fleet_size_refuses_the_update_and_leaves_nothing_behind()
    {
        Seed();
        UseFleetSize(null);
        Fleet(null);

        var thrown = await InstallAsync();

        var refusal = thrown.Should().BeOfType<PluginInstallFailedException>().Subject;
        refusal.Reason.Should().Be(PluginInstallFailedException.FleetSizeUnsetReason);
        refusal.Message.Should().Contain("Workloads:PluginRoll:FleetSize").And.Contain("Nothing was changed");
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        await workloadInstanceRepository.DidNotReceiveWithAnyArgs().ListByPluginInstanceAsync(default, default);
        (await db.PluginInstallations.AsNoTracking().SingleAsync()).InstalledVersion.Should().Be(OldVersion);
        (await db.PluginGrants.AsNoTracking().AnyAsync()).Should().BeFalse();
        await audit.Received(1).WriteAsync(
            Arg.Is<Reeve.Application.Auditing.AuditEntry>(e => e.Action == "plugin.install.failed"
                && System.Text.Json.JsonSerializer.Serialize(e.Metadata, (System.Text.Json.JsonSerializerOptions?)null).Contains("\"reason\":\"fleet_size_unset\"")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Once_the_fleet_size_is_configured_the_same_update_starts()
    {
        Seed();
        UseFleetSize(null);
        Fleet(null);
        (await InstallAsync()).Should().BeOfType<PluginInstallFailedException>();

        UseFleetSize(3);
        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.FleetSizeUnsetReason);
        await Pulled();
    }

    [Fact]
    public async Task An_unclustered_host_needs_no_fleet_size_to_update()
    {
        Seed();
        coordination.IsClustered.Returns(false);
        UseFleetSize(null);
        Fleet(null);

        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.FleetSizeUnsetReason);
        await Pulled();
    }

    [Fact]
    public async Task A_fresh_install_without_a_fleet_size_is_not_refused()
    {
        Seed(installed: false);
        UseFleetSize(null);
        Fleet(null);

        var thrown = await InstallAsync();

        (thrown as PluginInstallFailedException)?.Reason.Should().NotBe(PluginInstallFailedException.FleetSizeUnsetReason);
        await Pulled();
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = pluginsRoot });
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
            ociClient,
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
            Substitute.For<IWorkloadUpdateInitiator>(),
            workloadInstanceRepository,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            hostBuilds: hostBuilds,
            rollFleet: rollFleet,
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
}
