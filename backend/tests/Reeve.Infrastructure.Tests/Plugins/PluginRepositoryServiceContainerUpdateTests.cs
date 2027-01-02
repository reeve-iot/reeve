using Reeve.Application.Plugins;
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
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Infrastructure.Workloads.Update;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceContainerUpdateTests : IDisposable
{
    private const string PluginTypeId = "acme.agent";
    private const string OldVersion = "1.0.0";
    private const string NewVersion = "2.0.0";
    private const string DllAssetName = "AcmeAgent.dll";
    private const string LayerDigest = "abc123def456abc123def456abc123def456abc123def456abc123def456abc1";
    private const string OciHost = "registry.example";

    private readonly DbContextOptions<ReeveDbContext> options = new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options;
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
      "permissions": ["http.outbound", "workloads.deploy"],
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

    public PluginRepositoryServiceContainerUpdateTests()
    {
        db = new ReeveDbContext(options);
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
            db,
            NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), new DbTrustedKeysSource(db), new TrustedKeysFeature(),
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
            workloadRequirements: ContainerUpdateFakes.Requirements(),
            updateReview: updateReview,
            autoUpdatePark: autoUpdatePark,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            operations: new Reeve.Tests.Shared.StoredPluginOperations(db),
            poolCheck: Reeve.Tests.Shared.TestPoolChecks.Accepting,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: NSubstitute.Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), workloadWrites: new Reeve.Infrastructure.Tests.Workloads.Consent.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }

    private ValueTask<Exception?> StageUpdateAsync() => Record.ExceptionAsync(() => CreateService().InstallAsync(actorId, repoBId,
        new InstallPluginFromRepositoryRequest(NewVersion, "Acme agent",
            AcknowledgedAnomalies: ["unsigned_install"], GrantedPermissions: ["http.outbound", "workloads.deploy"],
            GrantedDeviceTypes: [], GrantedHosts: ["api.example.com"], InstanceId: instanceId),
        cancellationToken: CancellationToken.None));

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
        InitiationStarts();
        var rows = new List<(string Action, string? Metadata)>();
        audit.When(writer => writer.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(call => rows.Add((call.Arg<AuditEntry>().Action,
                Reeve.Infrastructure.Auditing.AuditWriter.Entity(call.Arg<AuditEntry>(), DateTimeOffset.UnixEpoch).MetadataJson)));

        await StageUpdateAsync();

        await autoUpdatePark.DidNotReceiveWithAnyArgs().ParkAsync(default!, default!, default!, default);
        await updateReview.DidNotReceiveWithAnyArgs().ReviewTypeAsync(default!, default, default!, default, default);
        rows.Select(row => row.Action).Should().Contain(["plugin.install.started", "plugin.update.workload_intent_started"]);
        rows.Should().NotBeEmpty().And.OnlyContain(row => row.Metadata == null || !row.Metadata.Contains("\"autoUpdate\"", StringComparison.Ordinal),
            "an operator's update never enters the auto-update audit scope, so none of its rows, the intent row included, is marked");
    }

    private void InitiationStarts()
        => initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => WorkloadUpdateInitiationResult.Started(call.Arg<WorkloadUpdateInitiationRequest>().IntentId!.Value));

    private InvalidOperationException InitiationFails()
    {
        var fault = new InvalidOperationException("The workload store does not answer.");
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(fault);
        return fault;
    }

    private async Task<PluginOperation> OperationAsync()
        => await db.PluginOperations.AsNoTracking().SingleAsync();

    private async Task InstalledStateIsUntouchedAsync()
    {
        var grant = await db.PluginGrants.AsNoTracking().SingleAsync(g => g.RepositoryId == repoBId);
        grant.GrantedHosts().Should().Equal(["*"]);
        grant.InstalledVersion.Should().Be(OldVersion);
        grant.ConsentedProfile.Should().BeNull();
        var record = await db.PluginInstallations.AsNoTracking().SingleAsync();
        record.InstalledVersion.Should().Be(OldVersion);
    }

    [Fact]
    public async Task A_container_update_opens_the_rollout_with_the_candidate_and_changes_nothing_installed()
    {
        SeedInstalledWithAnyHostGranted();
        InitiationStarts();

        (await StageUpdateAsync()).Should().BeNull();

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        operation.FinishedUtc.Should().BeNull();
        operation.CommittedUtc.Should().BeNull();
        operation.Candidate!.Version.Should().Be(NewVersion);
        operation.Candidate.GrantedHosts.Should().Equal("api.example.com");
        await initiator.Received(1).InitiateAsync(
            Arg.Is<WorkloadUpdateInitiationRequest>(request => request.IntentId == operation.WorkloadUpdateIntentId),
            Arg.Any<CancellationToken>());
        await InstalledStateIsUntouchedAsync();
    }

    [Fact]
    public async Task A_start_that_fails_without_any_intent_ends_the_operation_and_drops_the_candidate()
    {
        SeedInstalledWithAnyHostGranted();
        var fault = InitiationFails();

        (await StageUpdateAsync()).Should().BeSameAs(fault);

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.Candidate.Should().BeNull();
        await InstalledStateIsUntouchedAsync();
    }

    [Fact]
    public async Task A_start_that_fails_after_an_intent_was_written_is_left_to_the_upkeep()
    {
        SeedInstalledWithAnyHostGranted();
        var fault = InitiationFails();
        activeUpdates.IntentsAsync(default!, default).ReturnsForAnyArgs(
            [new PluginUpdateIntent(Guid.NewGuid(), WorkloadUpdateOutcome.InProgress, null)]);

        (await StageUpdateAsync()).Should().BeSameAs(fault);

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.UpdatingContainers);
        operation.FinishedUtc.Should().BeNull();
        operation.Candidate.Should().NotBeNull();
    }

    [Fact]
    public async Task A_start_whose_intents_cannot_be_read_is_left_to_the_upkeep()
    {
        SeedInstalledWithAnyHostGranted();
        var fault = InitiationFails();
        activeUpdates.IntentsAsync(default!, default).ThrowsAsyncForAnyArgs(
            new InvalidOperationException("The workload store does not answer."));

        (await StageUpdateAsync()).Should().BeSameAs(fault);

        (await OperationAsync()).FinishedUtc.Should().BeNull();
    }

    [Fact]
    public async Task An_update_already_running_for_another_owner_is_refused_and_leaves_nothing_behind()
    {
        SeedInstalledWithAnyHostGranted();
        initiator.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateInitiationResult.AlreadyInProgress(Guid.NewGuid(), submittedParametersDiffer: false));

        var thrown = await StageUpdateAsync();

        thrown.Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginRepositoryService.UpdateAlreadyInProgressReason);
        (await OperationAsync()).Phase.Should().Be(PluginOperationPhase.Failed);
        await InstalledStateIsUntouchedAsync();
    }

    [Fact]
    public async Task A_container_update_without_the_permission_to_deploy_is_refused_before_anything_starts()
    {
        SeedInstalledWithAnyHostGranted();

        var thrown = await Record.ExceptionAsync(() => CreateService().InstallAsync(actorId, repoBId,
            new InstallPluginFromRepositoryRequest(NewVersion, "Acme agent",
                AcknowledgedAnomalies: ["unsigned_install"], GrantedPermissions: ["http.outbound"],
                GrantedDeviceTypes: [], GrantedHosts: ["api.example.com"], InstanceId: instanceId),
            cancellationToken: CancellationToken.None));

        thrown.Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginRepositoryService.WorkloadUpdateRefusedReason);
        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.WorkloadUpdateIntentIds.Should().BeEmpty();
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
        await InstalledStateIsUntouchedAsync();
    }

    [Fact]
    public async Task The_candidate_widens_the_consent_that_is_stored_and_not_the_one_read_earlier()
    {
        SeedInstalledWithAnyHostGranted();
        InitiationStarts();
        await db.PluginGrants.ToListAsync(TestContext.Current.CancellationToken);
        await using (var other = new ReeveDbContext(options))
        {
            var stored = await other.PluginGrants.SingleAsync(TestContext.Current.CancellationToken);
            stored.SetConsentedProfile(
                new Reeve.Domain.Workloads.ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>
                {
                    ["sibling"] = new() { Kind = WorkloadKind.Service },
                }),
                DateTimeOffset.UnixEpoch);
            await other.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        (await StageUpdateAsync()).Should().BeNull();

        ConsentColumnJson.DeserializeProfile((await OperationAsync()).Candidate!.ConsentJson!)!
            .Workloads.Keys.Should().BeEquivalentTo("agent", "sibling");
    }

    [Fact]
    public async Task A_later_step_that_fails_after_an_install_without_containers_leaves_the_operation_completed()
    {
        SeedInstalledWithAnyHostGranted();
        workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        var fault = new InvalidOperationException("The audit store does not answer.");
        audit.WriteAsync(Arg.Is<AuditEntry>(e => e.Action == "plugin.permissions.granted"), Arg.Any<CancellationToken>())
            .ThrowsAsync(fault);

        (await StageUpdateAsync()).Should().BeSameAs(fault);

        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.Done);
        operation.Outcome.Should().Be(PluginOperationOutcome.Completed);
        await activeUpdates.DidNotReceiveWithAnyArgs().IntentsAsync(default!, default);
    }

    [Fact]
    public async Task A_container_update_from_another_repository_than_the_running_one_is_refused_before_anything_starts()
    {
        SeedInstalledWithAnyHostGranted();
        activeUpdates.ContainerSourceAsync(PluginTypeId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid().ToString("D"));

        var thrown = await StageUpdateAsync();

        thrown.Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginInstallFailedException.ContainerSourceDiffersReason);
        var operation = await OperationAsync();
        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.WorkloadUpdateIntentIds.Should().BeEmpty();
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
        await ociClient.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);
        await InstalledStateIsUntouchedAsync();
    }

    [Fact]
    public async Task The_refusal_for_a_removed_repository_asks_to_delete_the_instances_and_reinstall()
    {
        SeedInstalledWithAnyHostGranted();
        activeUpdates.ContainerSourceAsync(PluginTypeId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid().ToString("D"));

        var thrown = await StageUpdateAsync();

        thrown!.Message.Should().Be(
            $"'{PluginTypeId}' has running containers from a repository that was removed. "
            + "Delete the plugin's instances, uninstall it and install it again.");
    }

    [Fact]
    public async Task The_refusal_for_an_existing_repository_names_it_and_both_ways_on()
    {
        SeedInstalledWithAnyHostGranted();
        var other = Guid.NewGuid();
        var running = new PluginRepository(
            other, $"{OciHost}/other/{PluginTypeId}", "Other agent", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch);
        db.PluginRepositories.Add(running);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        activeUpdates.ContainerSourceAsync(PluginTypeId, Arg.Any<CancellationToken>()).Returns(other.ToString("D"));
        var wanted = await db.PluginRepositories.AsNoTracking()
            .SingleAsync(repository => repository.Id == repoBId, TestContext.Current.CancellationToken);

        var thrown = await StageUpdateAsync();

        thrown!.Message.Should().Be(
            $"'{PluginTypeId}' has running containers from repository '{running.Slug}'. "
            + $"Delete the plugin's instances, uninstall it and install it from '{wanted.Slug}', or update it from '{running.Slug}'.");
    }

    [Fact]
    public async Task An_auto_update_refused_for_the_container_source_is_parked_and_not_tried_again()
    {
        SeedInstalledWithAnyHostGranted();
        const string next = "1.1.0";
        db.PluginRepositoryReleases.RemoveRange(db.PluginRepositoryReleases);
        db.PluginGrants.RemoveRange(db.PluginGrants);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        foreach (var version in new[] { OldVersion, next })
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoBId, version, DateTimeOffset.UnixEpoch,
                ManifestJson.Replace($"\"version\": \"{NewVersion}\"", $"\"version\": \"{version}\"", StringComparison.Ordinal),
                $"{OciHost}/reeve-plugins/{PluginTypeId}:{version}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));
        }

        db.PluginGrants.Add(new PluginGrant(
            repoBId, PluginTypeId, ["http.outbound", "workloads.deploy"], [], ["api.example.com"], DateTimeOffset.UnixEpoch,
            installedVersion: OldVersion));
        db.Users.Add(new User(actorId, "admin", "Admin", "admin@example.com", UserStatus.Active, isBuiltInAdministrator: false));
        db.Roles.Add(new Role(Role.AdministratorId, "Administrator", "Full administration rights.", isSystem: true));
        db.UserRoles.Add(new UserRole(actorId, Role.AdministratorId, DateTimeOffset.UnixEpoch));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoBId, OldVersion, PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        activeUpdates.ContainerSourceAsync(PluginTypeId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid().ToString("D"));
        var permitting = new WorkloadUpdateReview
        {
            Response = new Reeve.Contracts.Workloads.WorkloadUpdateDiffResponse { Ok = true, ModuleInstanceId = instanceId },
            Permit = new DeploymentPermitDecision
            {
                Outcome = DeploymentPermitOutcome.AutoApprove,
                ParkReasons = [],
                InformationalNotes = [],
            },
        };
        updateReview = Substitute.For<IWorkloadUpdateReviewService>();
        updateReview.ReviewTypeAsync(default!, default, default!, default, default).ReturnsForAnyArgs(permitting);
        updateReview.ReviewAsync(default, default!, default, default).ReturnsForAnyArgs(permitting);
        var actions = new List<string>();
        audit.When(writer => writer.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(call => actions.Add(call.Arg<AuditEntry>().Action));

        await CreateService().ProcessAutoUpdateSubscriptionsAsync(repoBId, TestContext.Current.CancellationToken);
        await CreateService().ProcessAutoUpdateSubscriptionsAsync(repoBId, TestContext.Current.CancellationToken);

        var subscription = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        subscription.PendingApprovalVersion.Should().Be(next);
        subscription.PendingApprovalAnomaliesJson.Should().Contain(PluginInstallFailedException.ContainerSourceDiffersReason);
        actions.Should().ContainSingle(action => action == "plugin.autoupdate.blocked");
        actions.Should().ContainSingle(action => action == "plugin.install.failed");
        actions.Should().NotContain("plugin.autoupdate.applied");
    }

    [Theory]
    [InlineData(NewVersion, true)]
    [InlineData(OldVersion, false)]
    public async Task Running_containers_of_another_repository_refuse_the_install_whatever_the_release_holds(
        string installedVersion, bool releaseHasContainers)
    {
        SeedInstalledWithAnyHostGranted();
        await InstalledFromAnotherRepositoryAsync(installedVersion, releaseHasContainers);

        var thrown = await StageSwitchAsync();

        thrown.Should().BeOfType<PluginInstallFailedException>()
            .Which.Reason.Should().Be(PluginInstallFailedException.ContainerSourceDiffersReason);
        (await OperationAsync()).Phase.Should().Be(PluginOperationPhase.Failed);
        (await db.PluginInstallations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken))
            .RepositoryId.Should().NotBe(repoBId);
        await initiator.DidNotReceiveWithAnyArgs().InitiateAsync(default!, default);
    }

    [Fact]
    public async Task A_type_without_containers_switches_its_repository()
    {
        SeedInstalledWithAnyHostGranted();
        await InstalledFromAnotherRepositoryAsync(OldVersion, releaseHasContainers: true);
        workloadInstanceRepository.ListByPluginInstanceAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));

        (await StageSwitchAsync()).Should().BeNull();

        var record = await db.PluginInstallations.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        record.RepositoryId.Should().Be(repoBId);
        record.InstalledVersion.Should().Be(NewVersion);
    }

    [Fact]
    public async Task The_candidate_names_the_stored_artifact_and_manifest_of_its_release()
    {
        SeedInstalledWithAnyHostGranted();
        InitiationStarts();

        (await StageUpdateAsync()).Should().BeNull();

        var candidate = (await OperationAsync()).Candidate!;
        candidate.ArtifactSha256.Should().Be(LayerDigest);
        candidate.ArtifactManifestJson.Should().Be(ManifestJson);
    }

    private async Task InstalledFromAnotherRepositoryAsync(string installedVersion, bool releaseHasContainers)
    {
        var other = Guid.NewGuid();
        db.PluginInstallations.RemoveRange(db.PluginInstallations);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        db.PluginInstallations.Add(new PluginInstallation(other, PluginTypeId, installedVersion, actorId, DateTimeOffset.UnixEpoch));
        if (!releaseHasContainers)
        {
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(ManifestJson)!.AsObject();
            manifest.Remove("deployment");
            db.PluginRepositoryReleases.RemoveRange(db.PluginRepositoryReleases);
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoBId, NewVersion, DateTimeOffset.UnixEpoch, manifest.ToJsonString(),
                $"{OciHost}/reeve-plugins/{PluginTypeId}:{NewVersion}", LayerDigest, isYanked: false, DateTimeOffset.UnixEpoch));
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        activeUpdates.ContainerSourceAsync(PluginTypeId, Arg.Any<CancellationToken>()).Returns(other.ToString("D"));
    }

    private ValueTask<Exception?> StageSwitchAsync() => Record.ExceptionAsync(() => CreateService().InstallAsync(actorId, repoBId,
        new InstallPluginFromRepositoryRequest(NewVersion, "Acme agent",
            AcknowledgedAnomalies: ["unsigned_install", PluginAnomalyCodes.SourceRepositoryChanged],
            GrantedPermissions: ["http.outbound", "workloads.deploy"],
            GrantedDeviceTypes: [], GrantedHosts: ["api.example.com"], InstanceId: instanceId),
        cancellationToken: CancellationToken.None));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_an_approved_parked_update_is_recorded_as_a_subscription_attempt(bool approved)
    {
        SeedInstalledWithAnyHostGranted();
        InitiationStarts();
        var request = new InstallPluginFromRepositoryRequest(NewVersion, "Acme agent",
            AcknowledgedAnomalies: ["unsigned_install"], GrantedPermissions: ["http.outbound", "workloads.deploy"],
            GrantedDeviceTypes: [], GrantedHosts: ["api.example.com"], InstanceId: instanceId);

        await (approved
            ? CreateService().InstallApprovedUpdateAsync(actorId, repoBId, request,
                PluginGrantReading.Of(db.PluginGrants.AsNoTracking().SingleOrDefault(row => row.RepositoryId == repoBId)),
                cancellationToken: CancellationToken.None)
            : CreateService().InstallAsync(actorId, repoBId, request, cancellationToken: CancellationToken.None));

        (await OperationAsync()).IsSubscriptionAttempt.Should().Be(approved);
    }
}
