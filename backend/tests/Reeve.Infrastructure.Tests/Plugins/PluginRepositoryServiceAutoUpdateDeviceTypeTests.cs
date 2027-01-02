using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceAutoUpdateDeviceTypeTests : IDisposable
{
    private const string PluginTypeId = "acme-lights";
    private const string InstalledVersion = "1.0.0";
    private const string CandidateVersion = "1.1.0";
    private const string OciHost = "registry.example";
    private const string DllName = "PluginWithDuplicateId.dll";

    private readonly ReeveDbContext db;
    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly Reeve.Application.Repositories.IOciArtifactClient oci =
        Substitute.For<Reeve.Application.Repositories.IOciArtifactClient>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly Guid repoId = Guid.NewGuid();

    public PluginRepositoryServiceAutoUpdateDeviceTypeTests()
    {
        db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"autoupdate-device-types-{Guid.NewGuid()}")
            .Options);
        operations = new Reeve.Tests.Shared.StoredPluginOperations(db);
        SystemAdministratorSeed.Add(db);
        TestPoolRows.AddDefault(db);
        oci.PullBlobAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(FixtureLayer()));
    }

    public void Dispose()
    {
        db.Dispose();
    }

    private Reeve.Application.Configuration.IDeploymentCapabilities capabilities =
        Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All;

    private PluginPoolCheck poolCheck = Reeve.Tests.Shared.TestPoolChecks.Accepting;
    private readonly Reeve.Tests.Shared.StoredPluginOperations operations;

    [Fact]
    public async Task A_background_auto_update_still_installs_with_the_plugin_install_switch_off()
    {
        capabilities = Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.Off(
            Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);
        Seed("Light", "Light", "");

        await RunSweepAsync();

        db.PluginAutoUpdateSubscriptions.Single().PendingApprovalVersion.Should().BeNull();
        GrantedDeviceTypes().Should().BeEquivalentTo(["Light"], "the unattended sweep reaches the grant write although a user's install would be refused");
    }

    [Fact]
    public async Task An_update_the_workload_library_refuses_is_parked_once_and_not_retried_on_the_next_pass()
    {
        Seed("Light", "Light", "");
        oci.PullBlobAsync(default!, default!, default, default, default).ReturnsForAnyArgs<Task<byte[]>>(_ =>
            throw new PluginInstallFailedException(
                PluginRepositoryService.WorkloadUpdateRefusedReason, "An instance of the type is disabled."));

        await RunSweepAsync();
        await RunSweepAsync();

        (await HeldCodesAsync()).Should().Contain(PluginRepositoryService.WorkloadUpdateRefusedReason);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"
                && AuditMetadataReader.Reason(e) == "An instance of the type is disabled."),
            Arg.Any<CancellationToken>());
        await oci.ReceivedWithAnyArgs(1).PullBlobAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_silent_pool_is_waited_out_and_the_next_pass_installs()
    {
        Seed("Light", "Light", "");
        var pool = Substitute.For<IPooledTypeVerification>();
        pool.EnsureAsync(default!, default!, default).ReturnsForAnyArgs(
            Task.FromException(new TimeoutException("no answer")), Task.CompletedTask);
        poolCheck = Reeve.Tests.Shared.TestPoolChecks.Over(pool);

        await RunSweepAsync();

        InstalledNow().Should().Be(InstalledVersion);
        await AssertNothingWasReportedAsync();

        await RunSweepAsync();

        InstalledNow().Should().Be(CandidateVersion);
    }

    [Fact]
    public async Task A_running_operation_of_the_type_is_waited_out_and_the_next_pass_installs()
    {
        Seed("Light", "Light", "");
        var running = await operations.BeginAsync(
            new PluginOperationStart(PluginOperationKind.Update, PluginTypeId, repoId, InstalledVersion, CandidateVersion, actorId),
            CancellationToken.None);

        await RunSweepAsync();

        InstalledNow().Should().Be(InstalledVersion);
        await AssertNothingWasReportedAsync();
        await oci.DidNotReceiveWithAnyArgs().PullBlobAsync(default!, default!, default, default, default);

        await operations.FailAsync(running.Id, "interrupted", "The server restarted.", CancellationToken.None);
        await RunSweepAsync();

        InstalledNow().Should().Be(CandidateVersion);
    }

    [Fact]
    public async Task A_permission_removed_while_the_update_is_prepared_stays_removed_and_the_next_pass_installs_without_it()
    {
        Seed("Light,Switch", "Light,Switch", "");
        operations.Opened = () => NarrowGrantAsync("Light");

        await RunSweepAsync();

        InstalledNow().Should().Be(InstalledVersion);
        StoredDeviceTypes().Should().BeEquivalentTo(["Light"]);
        await AssertNothingWasReportedAsync();

        await RunSweepAsync();

        InstalledNow().Should().Be(CandidateVersion);
        StoredDeviceTypes().Should().BeEquivalentTo(["Light"]);
    }

    [Fact]
    public async Task A_permission_removed_while_an_approval_is_applied_refuses_it_and_keeps_the_update_parked()
    {
        Seed("Light,Switch", "Light,Switch", "");
        db.PluginAutoUpdateSubscriptions.Single().SetPendingApproval(CandidateVersion,
            JsonSerializer.Serialize(new[] { new { Code = PluginAnomalyCodes.DllNameChanged } }), DateTimeOffset.UnixEpoch);
        db.SaveChanges();
        operations.Opened = () => NarrowGrantAsync("Light");
        var marketplace = new PluginMarketplaceService(db, Substitute.For<IAuthorizationService>(), audit,
            new FixedClock(DateTimeOffset.UnixEpoch), CreateService(),
            NullLogger<PluginMarketplaceService>.Instance, null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);

        var act = () => marketplace.ApproveAutoUpdateAsync(actorId, PluginTypeId, CandidateVersion, cancellationToken: CancellationToken.None);

        (await act.Should().ThrowAsync<PluginInstallFailedException>())
            .Which.Reason.Should().Be(AutoUpdateApprovedGrant.ApprovalOutdatedReason);
        InstalledNow().Should().Be(InstalledVersion);
        StoredDeviceTypes().Should().BeEquivalentTo(["Light"]);
        db.PluginAutoUpdateSubscriptions.AsNoTracking().Single().PendingApprovalVersion.Should().Be(CandidateVersion);
    }

    private async Task NarrowGrantAsync(string deviceType)
    {
        await using var other = new ReeveDbContext((DbContextOptions<ReeveDbContext>)db.GetService<IDbContextOptions>());
        var grant = await other.PluginGrants.SingleAsync(row => row.PluginTypeId == PluginTypeId);
        grant.SetGrants(grant.GrantedCodes(), [deviceType], grant.GrantedHosts(), DateTimeOffset.UnixEpoch.AddMinutes(1));
        await other.SaveChangesAsync();
    }

    private IReadOnlyCollection<string> StoredDeviceTypes() =>
        db.PluginGrants.AsNoTracking().Single(row => row.PluginTypeId == PluginTypeId).GrantedDeviceTypes();

    private string InstalledNow() => db.PluginInstallations.AsNoTracking().Single(row => row.PluginTypeId == PluginTypeId).InstalledVersion;

    private async Task AssertNothingWasReportedAsync()
    {
        var sub = await db.PluginAutoUpdateSubscriptions.AsNoTracking().SingleAsync();
        sub.PendingApprovalVersion.Should().BeNull();
        sub.AutoUpdateAttempts.Should().Be(0);
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.applied" || e.Action == "plugin.autoupdate.blocked"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Light,Switch", "Light", "", "Light")]
    [InlineData("", "", "Light,Switch", "Light,Switch")]
    [InlineData("Light,Switch", "Light,Climate", "", "Light")]
    [InlineData("Light", "Climate", "Light,Climate", "")]
    [InlineData("", "Light", "Light,Switch", "Light")]
    public async Task An_auto_update_installs_with_the_device_types_the_installed_release_runs_with(
        string installedTypes, string grantedTypes, string candidateTypes, string expectedStored)
    {
        Seed(installedTypes, grantedTypes, candidateTypes);

        await RunSweepAsync();

        db.PluginAutoUpdateSubscriptions.Single().PendingApprovalVersion.Should().BeNull();
        GrantedDeviceTypes().Should().BeEquivalentTo(Split(expectedStored));
    }

    [Theory]
    [InlineData("Light,Switch", "", "", true)]
    [InlineData("Light", "Climate", "", true)]
    [InlineData("", "", "", false)]
    [InlineData("", "Light", "", false)]
    [InlineData("", "", "Light", false)]
    public async Task An_auto_update_holds_a_release_that_cannot_keep_the_granted_device_types(
        string installedTypes, string grantedTypes, string candidateTypes, bool installedManifest)
    {
        Seed(installedTypes, grantedTypes, candidateTypes, installedManifest: installedManifest);

        await RunSweepAsync();

        (await HeldCodesAsync()).Should().Contain(PluginAnomalyCodes.DeviceTypesNeedChoice);
        await audit.DidNotReceive().WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.permissions.granted"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_release_that_reaches_no_device_is_not_held_for_device_types()
    {
        Seed("", "", "", installedManifest: false, deviceScoped: false);

        await RunSweepAsync();

        (await HeldCodesAsync()).Should().NotContain(PluginAnomalyCodes.DeviceTypesNeedChoice);
    }

    [Fact]
    public async Task A_device_type_hold_and_a_host_change_are_one_hold_naming_both()
    {
        Seed("Light", "", "", candidateHosts: "api.example.com,cloud.example.com");

        await RunSweepAsync();
        await RunSweepAsync();

        (await HeldCodesAsync()).Should().BeEquivalentTo(
            [PluginAnomalyCodes.DeviceTypesNeedChoice, PluginAnomalyCodes.HostsChanged]);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_hold_of_the_same_version_is_refreshed_with_the_grant_judgements_of_this_pass()
    {
        Seed("Light", "", "");
        db.PluginAutoUpdateSubscriptions.Single().SetPendingApproval(CandidateVersion, JsonSerializer.Serialize(new[]
        {
            new { Code = PluginAnomalyCodes.HostsChanged, Severity = "warning", Previous = (string?)null, Candidate = (string?)"api.example.com" },
            new { Code = "security_escalation", Severity = "critical", Previous = (string?)null, Candidate = (string?)"privileged" },
        }), DateTimeOffset.UnixEpoch);
        db.SaveChanges();

        await RunSweepAsync();

        (await HeldCodesAsync()).Should().BeEquivalentTo(
            [PluginAnomalyCodes.DeviceTypesNeedChoice, "security_escalation"]);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.autoupdate.blocked"), Arg.Any<CancellationToken>());
    }

    private static string[] Split(string csv) => csv.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static string ManifestFor(string version, string deviceTypes, string hosts, bool deviceScoped)
    {
        var permissions = new List<string>();
        if (deviceScoped) permissions.Add("\"devices.read\"");
        if (hosts.Length > 0) permissions.Add("\"http.outbound\"");
        return $$"""
        {
          "pluginTypeId": "{{PluginTypeId}}",
          "version": "{{version}}",
          "displayName": "Acme lights",
          "dllAssetName": "{{DllName}}",
          "declared": {{PluginFixtureEntry.DeclaredSection}},
          "minSdkVersion": "1.0.0",
          "sha256": "{{PluginFixtureEntry.Sha256}}",
          "permissions": [{{string.Join(",", permissions)}}],
          "hosts": [{{string.Join(",", Split(hosts).Select(h => $"\"{h}\""))}}],
          "deviceTypes": [{{string.Join(",", Split(deviceTypes).Select(t => $"\"{t}\""))}}]
        }
        """;
    }

    private void Seed(
        string installedTypes, string grantedTypes, string candidateTypes, bool installedManifest = true,
        bool deviceScoped = true, string candidateHosts = "api.example.com")
    {
        const string installedHosts = "api.example.com";
        db.PluginRepositories.Add(new PluginRepository(
            repoId, $"{OciHost}/reeve-plugin-{PluginTypeId}", "Acme lights", null, true,
            PluginRepositoryProvider.Oci, actorId, DateTimeOffset.UnixEpoch));
        if (installedManifest)
        {
            db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
                Guid.NewGuid(), repoId, InstalledVersion, DateTimeOffset.UnixEpoch,
                ManifestFor(InstalledVersion, installedTypes, installedHosts, deviceScoped),
                $"{OciHost}/reeve-plugin-{PluginTypeId}:{InstalledVersion}", PluginFixtureEntry.Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        }
        db.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(), repoId, CandidateVersion, DateTimeOffset.UnixEpoch,
            ManifestFor(CandidateVersion, candidateTypes, candidateHosts, deviceScoped),
            $"{OciHost}/reeve-plugin-{PluginTypeId}:{CandidateVersion}", PluginFixtureEntry.Sha256, isYanked: false, DateTimeOffset.UnixEpoch));
        db.PluginGrants.Add(new PluginGrant(
            repoId, PluginTypeId, deviceScoped ? ["devices.read", "http.outbound"] : ["http.outbound"],
            Split(grantedTypes), [installedHosts], DateTimeOffset.UnixEpoch, installedVersion: InstalledVersion));
        db.PluginInstallations.Add(new PluginInstallation(repoId, PluginTypeId, InstalledVersion, actorId, DateTimeOffset.UnixEpoch));
        db.PluginAutoUpdateSubscriptions.Add(new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, repoId, InstalledVersion,
            PluginAutoUpdateMode.FollowLatestMinor, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    private static byte[] FixtureLayer()
    {
        using var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, leaveOpen: true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, DllName)
            {
                DataStream = new MemoryStream(File.ReadAllBytes(PluginFixtureEntry.FilePath)),
            });
        }
        return ms.ToArray();
    }

    private Task RunSweepAsync() => CreateService().ProcessAutoUpdateSubscriptionsAsync(repoId, CancellationToken.None);

    private IReadOnlyList<string> GrantedDeviceTypes()
    {
        var granted = audit.ReceivedCalls()
            .Select(call => call.GetArguments()[0])
            .OfType<AuditEntry>()
            .Where(e => e.Action == "plugin.permissions.granted")
            .ToList();
        granted.Should().ContainSingle("the unattended update reaches the grant write");
        return JsonSerializer.Deserialize<string[]>(AuditMetadataReader.Field(granted[0], "grantedDeviceTypes")!)!;
    }

    private async Task<IReadOnlyList<string>> HeldCodesAsync()
    {
        var marketplace = new PluginMarketplaceService(db, Substitute.For<IAuthorizationService>(), audit,
            new FixedClock(DateTimeOffset.UnixEpoch), Substitute.For<IPluginRepositoryService>(),
            NullLogger<PluginMarketplaceService>.Instance, null, trustedKeysSource: new DbTrustedKeysSource(db), indexes: new IndexesConfigFromRows(db), deploymentCapabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All);
        var dto = await marketplace.GetAutoUpdateSubscriptionAsync(actorId, PluginTypeId, CancellationToken.None);
        dto!.PendingApprovalVersion.Should().Be(CandidateVersion);
        return dto.PendingApprovalAnomalies!.Select(a => a.Code).ToList();
    }

    private PluginRepositoryService CreateService()
    {
        var pluginsOptions = Options.Create(new PluginsOptions
        {
            RequireSignature = false,
        });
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
            Substitute.For<IAuthorizationService>(),
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            pluginsOptions,
            new FixedClock(DateTimeOffset.UnixEpoch),
            new GitHubPluginProvider(httpFactory, pluginsOptions, NullLogger<GitHubPluginProvider>.Instance),
            new GitLabPluginProvider(httpFactory, hostPolicy, pluginsOptions, NullLogger<GitLabPluginProvider>.Instance),
            oci,
            Substitute.For<Reeve.Application.Repositories.IRepositoryCredentialStore>(),
            hostPolicy,
            Substitute.For<IPluginTypeView>(),
            Reeve.Tests.Shared.TestPluginRegistry.Of(),
            new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsDescriber(TestTypeRegistry.Create(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            Substitute.For<IClusterBus>(),
            Substitute.For<Reeve.Workloads.Abstractions.Update.IWorkloadUpdateInitiator>(),
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadInstanceRepository>(),
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            Substitute.For<Reeve.Infrastructure.Workloads.Consent.IAttachmentPinBuilder>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            activeUpdates: Substitute.For<IActivePluginUpdates>(),
            consentEnforcer: null,
            workloadRequirements: null,
            updateReview: null,
            autoUpdatePark: null,
            configWriteCoordinator: Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new RejectedOciTagMemo(),
            operations: operations,
            poolCheck: poolCheck,
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            repositorySyncs: Substitute.For<Reeve.Infrastructure.Repositories.Sync.IRepositorySyncs>(),
            capabilities: capabilities, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(), workloadWrites: new Reeve.Infrastructure.Tests.Workloads.Consent.UntransactedWorkloadWrites(), reconcileNudge: NSubstitute.Substitute.For<Reeve.Workloads.Abstractions.IWorkloadReconcileNudge>());
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock { public DateTimeOffset UtcNow => now; }
}
