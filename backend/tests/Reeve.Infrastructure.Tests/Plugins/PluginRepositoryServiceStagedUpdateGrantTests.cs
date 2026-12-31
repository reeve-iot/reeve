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
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Infrastructure.Workloads.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceStagedUpdateGrantTests : IDisposable
{
    private const string PluginTypeId = "acme.agent";
    private const string OldVersion = "1.0.0";
    private const string NewVersion = "2.0.0";
    private const string DllAssetName = "AcmeAgent.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly ReeveDbContext db;
    private readonly IAuthorizationService authz = Substitute.For<IAuthorizationService>();
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IActivePluginUpdates activeUpdates = Substitute.For<IActivePluginUpdates>();
    private readonly IWorkloadInstanceRepository workloadInstanceRepository = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadUpdateInitiator initiator = Substitute.For<IWorkloadUpdateInitiator>();
    private IWorkloadUpdateReviewService? updateReview;
    private IWorkloadAutoUpdateParkStore? autoUpdatePark;
    private readonly Reeve.Application.Repositories.IOciArtifactClient ociClient =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoBId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();

    private static readonly string ManifestJson = $$"""
    {
      "pluginTypeId": "{{PluginTypeId}}",
      "version": "{{NewVersion}}",
      "displayName": "Acme agent",
      "dllAssetName": "{{DllAssetName}}",
      "declared": {{PluginFixtureEntry.DeclaredSection}},
      "minSdkVersion": "1.0.0",
      "sha256": "{{PluginFixtureEntry.Sha256}}",
      "permissions": ["http.outbound"],
      "hosts": ["api.example.com"],
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "agent",
            "displayName": "Agent",
            "image": { "ref": "registry.example.com/acme/agent", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    public PluginRepositoryServiceStagedUpdateGrantTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        TestPoolRows.AddDefault(db);

        authz.EnsurePermissionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        authz.GetPermissionCodesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyCollection<string>>(new[] { PermissionCodes.IntegrationsManage }));

        ociClient.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(BuildTarWithRealAssembly()));
    }

    public void Dispose()
    {
        db.Dispose();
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

    private void SeedInstalledWithAnyHostGranted()
    {
        db.PluginRepositories.Add(new PluginRepository(
            repoBId, $"{OciHost}/reeve-plugins/{PluginTypeId}", "Acme agent", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoBId, NewVersion, DateTimeOffset.UnixEpoch, ManifestJson,
            $"{OciHost}/reeve-plugins/{PluginTypeId}:{NewVersion}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginInstances.Add(new PluginInstance(
            instanceId, PluginTypeId, "Acme agent", isEnabled: true, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            repoBId, PluginTypeId, ["http.outbound"], [], ["*"], DateTimeOffset.UnixEpoch, installedVersion: OldVersion));
        db.PluginInstallations.Add(new PluginInstallation(
            repoBId, PluginTypeId, OldVersion, actorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();

        workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(new[]
            {
                WorkloadInstance.Create(Guid.NewGuid(), instanceId, "agent", "single-node", DateTimeOffset.UnixEpoch),
            }));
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
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            ociClient,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            initiator,
            workloadInstanceRepository,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),

            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates: activeUpdates,
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: updateReview,
            autoUpdatePark: autoUpdatePark,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private ValueTask<Exception?> StageUpdateAsync() => Record.ExceptionAsync(() => CreateService().InstallAsync(actorId, repoBId,
        new InstallPluginFromRepositoryRequest(NewVersion, "Acme agent",
            AcknowledgedAnomalies: ["unsigned_install"], GrantedPermissions: ["http.outbound"],
            GrantedDeviceTypes: [], GrantedHosts: ["api.example.com"], InstanceId: instanceId),
        cancellationToken: CancellationToken.None));

    private async Task GrantWasWrittenForTheUpdate()
        => await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(e => e.Action == "plugin.permissions.granted"),
            Arg.Any<CancellationToken>());

    [Fact]
    public async Task An_operators_update_a_permit_would_park_never_parks_and_writes_no_audit_row_marked_as_an_auto_update()
    {
        SeedInstalledWithAnyHostGranted();
        var parking = new WorkloadUpdateReview
        {
            Response = new Reeve.Contracts.Workloads.WorkloadUpdateDiffResponse { Ok = true, ModuleInstanceId = instanceId },
            Permit = new DeploymentPermitDecision
            {
                Outcome = DeploymentPermitOutcome.Park,
                ParkReasons = [new DeploymentParkReason { Kind = DeploymentParkReasonKind.SecurityEscalation, Detail = "privilege added (test)", Fields = [] }],
                InformationalNotes = [],
            },
        };
        updateReview = Substitute.For<IWorkloadUpdateReviewService>();
        updateReview.ReviewTypeAsync(default!, default, default!, default, default).ReturnsForAnyArgs(parking);
        updateReview.ReviewAsync(default, default!, default, default).ReturnsForAnyArgs(parking);
        autoUpdatePark = Substitute.For<IWorkloadAutoUpdateParkStore>();
        var rows = new List<(string Action, string? Metadata)>();
        audit.When(writer => writer.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(call => rows.Add((call.Arg<AuditEntry>().Action,
                Reeve.Infrastructure.Auditing.AuditWriter.Entity(call.Arg<AuditEntry>(), DateTimeOffset.UnixEpoch).MetadataJson)));

        await StageUpdateAsync();

        await autoUpdatePark.DidNotReceiveWithAnyArgs().ParkAsync(default!, default!, default!, default);
        await updateReview.DidNotReceiveWithAnyArgs().ReviewTypeAsync(default!, default, default!, default, default);
        rows.Select(row => row.Action).Should().Contain(["plugin.install.started", "plugin.permissions.granted"]);
        rows.Should().NotBeEmpty().And.OnlyContain(row => row.Metadata == null || !row.Metadata.Contains("\"autoUpdate\"", StringComparison.Ordinal),
            "an operator's update never enters the auto-update audit scope, so none of its rows, the intent row included, is marked");
    }

    [Fact]
    public async Task An_update_that_fails_before_its_rollout_starts_leaves_the_grant_that_was_in_force_before_it()
    {
        SeedInstalledWithAnyHostGranted();

        (await StageUpdateAsync()).Should().NotBeNull();

        await GrantWasWrittenForTheUpdate();
        var grant = await db.PluginGrants.AsNoTracking().SingleAsync(g => g.RepositoryId == repoBId);
        grant.GrantedHosts().Should().Equal(["*"]);
        grant.GrantedCodes().Should().Equal(["http.outbound"]);
        grant.UpdateRestorePointJson.Should().BeNull();
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(e => e.Action == StagedUpdateGrant.RestoredAuditAction),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_that_fails_after_its_rollout_started_keeps_the_staged_grant_and_its_restore_point()
    {
        SeedInstalledWithAnyHostGranted();
        activeUpdates.RolloutOutcomeAsync(PluginTypeId, NewVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(PluginUpdateOutcomeState.InProgress, OldVersion, NewVersion, null));

        (await StageUpdateAsync()).Should().NotBeNull();

        await GrantWasWrittenForTheUpdate();
        var grant = await db.PluginGrants.AsNoTracking().SingleAsync(g => g.RepositoryId == repoBId);
        grant.GrantedHosts().Should().Equal(["api.example.com"]);
        grant.PendingUpdateRestorePoint()!.PriorHosts.Should().Equal(["*"]);
        await audit.DidNotReceive().WriteAsync(Arg.Is<AuditEntry>(e => e.Action == StagedUpdateGrant.RestoredAuditAction),
            Arg.Any<CancellationToken>());
    }

    private async Task<PluginOperation> OperationAsync()
        => await db.PluginOperations.AsNoTracking().SingleAsync();

    private void RolloutRuns()
        => activeUpdates.RolloutOutcomeAsync(PluginTypeId, NewVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PluginUpdateOutcome(PluginUpdateOutcomeState.InProgress, OldVersion, NewVersion, null));

    [Fact]
    public async Task An_update_that_fails_before_its_containers_start_ends_the_operation_at_once()
    {
        SeedInstalledWithAnyHostGranted();

        (await StageUpdateAsync()).Should().NotBeNull();

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.ReasonCode.Should().Be(PluginRepositoryService.DeploymentInfeasibleReason);
        operation.FinishedUtc.Should().NotBeNull();
    }

    [Fact]
    public async Task An_update_that_fails_after_its_containers_started_leaves_the_operation_waiting_for_them()
    {
        SeedInstalledWithAnyHostGranted();
        RolloutRuns();

        (await StageUpdateAsync()).Should().BeOfType<PluginInstallFailedException>();

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        operation.ReasonCode.Should().BeNull();
        operation.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task An_update_whose_start_cannot_be_read_is_left_to_the_upkeep()
    {
        SeedInstalledWithAnyHostGranted();
        activeUpdates.RolloutOutcomeAsync(PluginTypeId, NewVersion, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The workload store does not answer."));

        (await StageUpdateAsync()).Should().BeOfType<PluginInstallFailedException>();

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        operation.FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_install_without_containers_never_asks_for_a_container_update()
    {
        SeedInstalledWithAnyHostGranted();
        workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        audit.WriteAsync(Arg.Is<AuditEntry>(e => e.Action == "plugin.permissions.granted"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The audit store does not answer."));

        (await StageUpdateAsync()).Should().BeOfType<InvalidOperationException>();

        (await OperationAsync()).Phase.Should().Be(PluginOperationPhase.Failed);
        await activeUpdates.DidNotReceiveWithAnyArgs().RolloutOutcomeAsync(default!, default!, default, default);
    }
}
