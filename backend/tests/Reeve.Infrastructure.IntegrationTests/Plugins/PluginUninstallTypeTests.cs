using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins.Operations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginUninstallTypeTests
{
    private const string PluginTypeId = "acme-agent";
    private const string OtherPluginTypeId = "other-agent";

    [Fact]
    public async Task It_removes_the_installation_the_grant_and_the_consent_record()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        db.PluginInstallations.Add(NewInstallation(OtherPluginTypeId));
        db.PluginGrants.Add(NewGrant(PluginTypeId));
        db.PluginGrants.Add(NewGrant(OtherPluginTypeId));
        await db.SaveChangesAsync();

        var consentStore = Substitute.For<IDeploymentConsentStore>();
        var service = CreateService(db, consentStore: consentStore);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync(i => i.PluginTypeId == PluginTypeId)).Should().Be(0,
            "the installation record is what makes the type installed cluster-wide, so it is what has to go");
        (await db.PluginGrants.CountAsync()).Should().Be(1,
            "a granted set that survives the uninstall is reused by the next install of the same id");
        (await db.PluginGrants.SingleAsync()).PluginTypeId.Should().Be(OtherPluginTypeId,
            "the one grant left standing is the unrelated type's, which this uninstall never asked about");
        (await db.PluginInstallations.SingleAsync()).PluginTypeId.Should().Be(OtherPluginTypeId,
            "removing an unrelated type's installation record would uninstall a plugin nobody asked to remove");

        await consentStore.Received(1).RemoveAsync(PluginTypeId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task It_removes_the_auto_update_subscription_and_leaves_another_types_alone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        db.PluginAutoUpdateSubscriptions.Add(NewSubscription(db, PluginTypeId));
        db.PluginAutoUpdateSubscriptions.Add(NewSubscription(db, OtherPluginTypeId));
        await db.SaveChangesAsync();

        await CreateService(db).UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        db.ChangeTracker.Clear();
        var remaining = await db.PluginAutoUpdateSubscriptions.AsNoTracking().ToListAsync();
        remaining.Should().ContainSingle("the uninstalled type's subscription is what has to go").Which
            .PluginTypeId.Should().Be(OtherPluginTypeId);
    }

    [Fact]
    public async Task It_removes_the_pool_assignment_of_the_type_and_leaves_the_assignment_of_another()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        db.PluginInstallations.Add(NewInstallation(OtherPluginTypeId));
        db.PluginPools.Add(new PluginPool("edge", "Edge", "hash", DateTimeOffset.UnixEpoch));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(PluginTypeId, "edge", DateTimeOffset.UnixEpoch));
        db.PluginPoolAssignments.Add(new PluginPoolAssignment(OtherPluginTypeId, "edge", DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await CreateService(db).UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        db.ChangeTracker.Clear();
        (await db.PluginPoolAssignments.AsNoTracking().SingleAsync()).PluginTypeId.Should().Be(OtherPluginTypeId,
            "an assignment that outlived its type would put the next install of the same id in a pool nobody chose for it");
    }

    [Fact]
    public async Task It_deletes_the_artifact_BEFORE_it_unregisters()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();

        var registry = NewRegistry(NewFactory(PluginTypeId));
        var order = new List<string>();
        var artifactDeleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        artifactDeleter.TryDeleteInstalledArtifact(Arg.Any<string>()).Returns(_ =>
        {
            order.Add(registry.IsLoaded(PluginTypeId) ? "artifact-delete-while-registered" : "artifact-delete-after-unregister");
            return 1;
        });

        var service = CreateService(db, registry, artifactDeleter: artifactDeleter);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        order.Should().Equal(["artifact-delete-while-registered"],
            "unregistering first is undone by the next database-blind rescan, which re-registers from disk");
    }

    [Fact]
    public async Task It_unregisters_after_an_activation_of_the_type_in_flight_has_committed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();
        var registry = NewRegistry();
        var activationGate = new PluginTypeActivationGate();
        var service = CreateService(db, registry, activationGate: activationGate);

        var inFlight = await activationGate.EnterAsync(PluginTypeId, CancellationToken.None);
        var uninstall = service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);
        registry.Register(NewFactory(PluginTypeId), "1.0.0");
        inFlight.Dispose();
        await uninstall;

        registry.IsLoaded(PluginTypeId).Should().BeFalse("the commit landed first, so the uninstall removed it");
    }

    [Fact]
    public async Task It_unregisters_a_NATIVE_type_from_the_registry()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();

        var registry = NewRegistry(NewFactory(PluginTypeId));
        registry.MarkInstanceless(PluginTypeId);

        var service = CreateService(db, registry);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        registry.IsLoaded(PluginTypeId).Should().BeFalse(
            "a factory left in the registry goes on serving a type this replica has just uninstalled");
        registry.IsInstanceless(PluginTypeId).Should().BeFalse(
            "an instanceless marking left behind keeps an enabled instance benign-skipping for a type that is gone");
    }

    [Fact]
    public async Task It_answers_that_the_native_blocks_were_removed_when_no_live_run_uses_them()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();
        var registry = NewRegistry(NewFactory(PluginTypeId));
        var records = TestPluginRuntimeRecords.Create(registry);
        var blocks = TestBlockRetirements.RegistryOwning(PluginTypeId, "acme.block");
        var activationGate = new PluginTypeActivationGate();
        var retirements = TestBlockRetirements.Create(blocks, records, new TestBlockRetirements.ScriptedLiveRuns([]), gate: activationGate);
        var service = CreateService(db, registry, activationGate: activationGate,
            runtimeRecords: records, blockRetirements: retirements);

        var answer = await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        answer.Blocks.Should().Be("removed");
        answer.Runs.Should().BeEmpty();
        blocks.Find("acme.block").Should().BeNull("the serving replica removes the blocks before it answers");
    }

    [Fact]
    public async Task It_answers_with_the_runs_that_still_use_the_blocks_and_keeps_refusing_their_starts()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();
        var registry = NewRegistry(NewFactory(PluginTypeId));
        var records = TestPluginRuntimeRecords.Create(registry);
        var blocks = TestBlockRetirements.RegistryOwning(PluginTypeId, "acme.block");
        var running = TestBlockRetirements.Run("Morning");
        var retirements = TestBlockRetirements.Create(blocks, records, new TestBlockRetirements.ScriptedLiveRuns([running]),
            new TestBlockRetirements.WaitAlreadySpent());
        var service = CreateService(db, registry, runtimeRecords: records,
            blockRetirements: retirements);

        var answer = await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        answer.Blocks.Should().Be("kept");
        answer.Runs.Should().ContainSingle().Which.ExecutionId.Should().Be(running.ExecutionId);
        blocks.Find("acme.block").Should().NotBeNull();
        retirements.RetiringOwnerOf("acme.block").Should().Be(PluginTypeId);
    }

    [Fact]
    public async Task The_audit_entry_commits_with_the_uninstall_when_the_caller_goes_away_during_the_wait()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();
        var registry = NewRegistry(NewFactory(PluginTypeId));
        var records = TestPluginRuntimeRecords.Create(registry);
        var liveRuns = new TestBlockRetirements.ScriptedLiveRuns([TestBlockRetirements.Run("Morning")]);
        var retirements = TestBlockRetirements.Create(TestBlockRetirements.RegistryOwning(PluginTypeId, "acme.block"), records, liveRuns,
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider());
        var service = CreateService(db, registry, runtimeRecords: records,
            blockRetirements: retirements);
        var actorUserId = Guid.NewGuid();
        using var request = new CancellationTokenSource();

        var uninstall = service.UninstallTypeAsync(actorUserId, PluginTypeId, request.Token);
        await liveRuns.Called.WaitAsync(TimeSpan.FromSeconds(10));
        await request.CancelAsync();

        await FluentActions.Awaiting(() => uninstall).Should().ThrowAsync<OperationCanceledException>(
            "only the answer depends on the caller staying connected");
        (await db.AuditEntries.AsNoTracking()
                .Where(entry => entry.EventType == PluginManagementService.TypeUninstalledAuditEvent && entry.UserId == actorUserId)
                .Select(entry => entry.MetadataJson)
                .ToListAsync())
            .Should().ContainSingle("the uninstall committed, so its audit row must exist whatever the wait does")
            .Which.Should().Contain(PluginTypeId);
        retirements.RetiringOwnerOf("acme.block").Should().Be(PluginTypeId, "the retirement goes on without the request");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task It_releases_a_pooled_type_whether_or_not_it_has_blocks(bool withBlocks)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();
        var registry = NewRegistry(NewFactory(PluginTypeId));
        var records = TestPluginRuntimeRecords.Create(registry);
        var activationGate = new PluginTypeActivationGate();
        var retirements = withBlocks
            ? TestBlockRetirements.Create(
                TestBlockRetirements.RegistryOwning(PluginTypeId, "acme.block"), records, new TestBlockRetirements.ScriptedLiveRuns([]), gate: activationGate)
            : null;
        var release = Substitute.For<Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeRelease>();
        var service = CreateService(db, registry, activationGate: activationGate,
            runtimeRecords: records, blockRetirements: retirements, pooledTypeRelease: release);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        release.Received(1).Release(PluginTypeId);
    }

    [Fact]
    public async Task It_forgets_the_uninstalled_type_s_part_outcomes_and_withdraws_its_alert_subscribers_and_keeps_another_type_s()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();

        var registry = NewRegistry(NewFactory(PluginTypeId));
        var records = TestPluginRuntimeRecords.Create(registry);
        records.RecordBlocks(PluginTypeId, BlockSwapOutcome.Live("1.0.0"));
        records.RecordBlocks(OtherPluginTypeId, BlockSwapOutcome.Live("2.0.0"));
        records.RecordAlertSubscribers(PluginTypeId, AlertSubscriberSwapOutcome.Live("1.0.0"));
        records.RecordAlertSubscribers(OtherPluginTypeId, AlertSubscriberSwapOutcome.Live("2.0.0"));
        var alertSubscribers = new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots();
        alertSubscribers.Holding.UnionWith([PluginTypeId, OtherPluginTypeId]);
        var service = CreateService(db, registry, runtimeRecords: records,
            alertSubscribers: alertSubscribers);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        records.Read(PluginTypeId).Blocks.Should().BeNull(
            "the serving replica's state report would otherwise go on carrying a block outcome for a type that is gone");
        records.Read(PluginTypeId).AlertSubscribers.Should().BeNull();
        records.Read(OtherPluginTypeId).Blocks.Should().Be(BlockSwapOutcome.Live("2.0.0"),
            "the uninstall of one type says nothing about what another type's blocks did");
        records.Read(OtherPluginTypeId).AlertSubscribers.Should().Be(AlertSubscriberSwapOutcome.Live("2.0.0"));
        alertSubscribers.Holding.Should().BeEquivalentTo([OtherPluginTypeId],
            "the serving replica stops delivering alerts to the uninstalled type's subscribers without a restart");
    }

    [Fact]
    public async Task It_deletes_the_artifact_of_a_NATIVE_type()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();

        var artifactDeleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var service = CreateService(db, artifactDeleter: artifactDeleter);

        await service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        artifactDeleter.Received(1).TryDeleteInstalledArtifact(PluginTypeId);
    }

    [Fact]
    public async Task It_refuses_a_type_that_was_never_installed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(OtherPluginTypeId));
        await db.SaveChangesAsync();

        var artifactDeleter = Substitute.For<IPluginInstalledArtifactDeleter>();
        var service = CreateService(db, artifactDeleter: artifactDeleter);

        var act = () => service.UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        await act.Should().ThrowAsync<PluginTypeNotFoundException>(
            "a removal that silently succeeds for a type nobody installed tells the operator it removed "
            + "something, and a bundled plugin would read as uninstalled while still shipping in the image");
        artifactDeleter.DidNotReceive().TryDeleteInstalledArtifact(Arg.Any<string>());

        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync()).Should().Be(1,
            "the unrelated type's record has nothing to do with the id that was not found");
    }

    [Fact]
    public async Task It_is_refused_while_an_install_of_the_type_is_open_and_removes_nothing()
    {
        var database = Guid.NewGuid().ToString("n");
        await using var db = await TestDbContextFactory.CreateAsync(database);
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        db.PluginGrants.Add(NewGrant(PluginTypeId));
        await db.SaveChangesAsync();
        await using var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(database, ensureFresh: false))
            .BuildServiceProvider();
        var operations = new PluginOperations(
            services.GetRequiredService<IServiceScopeFactory>(), new FakeBackendReplicas(), TimeProvider.System);
        var install = await operations.BeginAsync(
            new PluginOperationStart(PluginOperationKind.Install, PluginTypeId, null, null, "1.0.0", Guid.NewGuid()), CancellationToken.None);
        var registry = NewRegistry(NewFactory(PluginTypeId));

        var act = () => CreateService(db, registry, operations: operations)
            .UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        (await act.Should().ThrowAsync<PluginOperationRunningException>())
            .Which.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync()).Should().Be(1);
        (await db.PluginGrants.CountAsync()).Should().Be(1);
        registry.IsLoaded(PluginTypeId).Should().BeTrue();
        (await operations.OpenAsync(CancellationToken.None)).Should().ContainSingle().Which.Id.Should().Be(install.Id);
    }

    [Fact]
    public async Task It_finishes_its_operation_after_the_type_view_was_refreshed_even_when_the_caller_has_gone()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var installation = NewInstallation(PluginTypeId);
        db.PluginInstallations.Add(installation);
        await db.SaveChangesAsync();
        var operations = new InMemoryPluginOperations();
        using var request = new CancellationTokenSource();
        var pluginTypes = Substitute.For<IPluginTypeView>();
        int? rowsAtRefresh = null;
        pluginTypes.RefreshAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            rowsAtRefresh = await db.PluginInstallations.AsNoTracking().CountAsync();
            await request.CancelAsync();
        });
        var actorUserId = Guid.NewGuid();

        await CreateService(db, operations: operations, pluginTypes: pluginTypes)
            .UninstallTypeAsync(actorUserId, PluginTypeId, request.Token);

        rowsAtRefresh.Should().Be(0, "the view reads the committed rows");
        var operation = operations.All.Should().ContainSingle().Subject;
        operation.Kind.Should().Be(PluginOperationKind.Uninstall);
        operation.Phase.Should().Be(PluginOperationPhase.Done);
        operation.RepositoryId.Should().Be(installation.RepositoryId);
        operation.FromVersion.Should().Be("1.0.0");
        operation.ActorUserId.Should().Be(actorUserId);
    }

    [Fact]
    public async Task A_fault_closes_its_operation_as_failed_and_keeps_the_type_installed()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.PluginInstallations.Add(NewInstallation(PluginTypeId));
        await db.SaveChangesAsync();
        var consentStore = Substitute.For<IDeploymentConsentStore>();
        consentStore.RemoveAsync(PluginTypeId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the consent store is unreachable")));
        var operations = new InMemoryPluginOperations();

        var act = () => CreateService(db, consentStore: consentStore, operations: operations)
            .UninstallTypeAsync(Guid.NewGuid(), PluginTypeId, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var operation = operations.All.Should().ContainSingle().Subject;
        operation.Phase.Should().Be(PluginOperationPhase.Failed);
        operation.ReasonCode.Should().Be("uninstall_failed");
        operation.Reason.Should().Be("the consent store is unreachable");
        db.ChangeTracker.Clear();
        (await db.PluginInstallations.CountAsync()).Should().Be(1);
    }

    private static PluginInstallation NewInstallation(string pluginTypeId) =>
        new(Guid.NewGuid(), pluginTypeId, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    private static PluginAutoUpdateSubscription NewSubscription(ReeveDbContext db, string pluginTypeId)
    {
        var repositoryId = Guid.NewGuid();
        db.PluginRepositories.Add(new PluginRepository(
            repositoryId, $"registry.example/reeve/{repositoryId:N}", pluginTypeId, null, true,
            PluginRepositoryProvider.Oci, Guid.NewGuid(), DateTimeOffset.UnixEpoch));
        return new(Guid.NewGuid(), pluginTypeId, repositoryId, "1.0.0",
            PluginAutoUpdateMode.FollowLatestPatch, DateTimeOffset.UnixEpoch);
    }

    private static PluginGrant NewGrant(string pluginTypeId) =>
        new(Guid.NewGuid(), pluginTypeId, ["devices.read"], [], [], DateTimeOffset.UnixEpoch);

    private static IPluginFactory NewFactory(string pluginTypeId)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.PluginTypeId.Returns(pluginTypeId);
        return factory;
    }

    private static PluginRegistry NewRegistry(params IPluginFactory[] factories) =>
        new(factories.ToDictionary(f => f.PluginTypeId), new DiscoveryMatcherIndex([]));

    private static PluginManagementService CreateService(
        ReeveDbContext db,
        PluginRegistry? pluginRegistry = null,
        IDeploymentConsentStore? consentStore = null,
        IPluginInstalledArtifactDeleter? artifactDeleter = null,
        IReplicaIdentity? replicaIdentity = null,
        PluginTypeActivationGate? activationGate = null,
        PluginRuntimeRecords? runtimeRecords = null,
        Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberWithdrawal? alertSubscribers = null,
        NativeBlockRetirements? blockRetirements = null,
        Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeRelease? pooledTypeRelease = null,
        Reeve.Infrastructure.Plugins.Operations.IPluginOperations? operations = null,
        IPluginTypeView? pluginTypes = null)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UnixEpoch);
        var registry = pluginRegistry ?? NewRegistry();

        return new PluginManagementService(
            db,
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>(),
            NSubstitute.Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelJobSignal>(),
            registry,
            new Reeve.Infrastructure.Secrets.SecretProviderRegistry([]),
            Substitute.For<IPluginInstanceManager>(),
            operations ?? new InMemoryPluginOperations(),
            Substitute.For<IAuditWriter>(),
            Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<IAuthorizationService>(),
            clock,
            new StaticOptionsMonitor<PluginsOptions>(new PluginsOptions()),
            consentStore ?? HostModuleStore.ConsentStore(db),
            HostModuleStore.InstanceRepository(db),
            HostModuleStore.Context(db),
            replicaIdentity: replicaIdentity ?? new ReplicaIdentity(envReplicaId: "test-replica", configuredReplicaId: null),
            artifactDeleter: artifactDeleter,
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            consentEnforcer: null,
            historySweep: new Reeve.Infrastructure.Devices.DeviceHistorySweepSignal(TimeProvider.System, new Reeve.Infrastructure.Tests.Cluster.FakeClusterBus()), workloadParameterSecretCodec: new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("plugin-management-tests")), deviceAlerts: NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>(), changeLog: NSubstitute.Substitute.For<Reeve.Cluster.IChangeLog>(),
            activationGate: activationGate ?? new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            artifactStore: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IPluginArtifactStore>(),
            pluginTypes: pluginTypes ?? Substitute.For<IPluginTypeView>(),
            pluginHealthView: TestPluginHealth.Local(Substitute.For<IPluginInstanceManager>()),
            runtimeRecords: runtimeRecords ?? TestPluginRuntimeRecords.Create(registry),
            alertSubscribers: alertSubscribers,
            blockRetirements: blockRetirements,
            pooledTypeRelease: pooledTypeRelease,
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>(),
            flows: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.Flows.IPluginFlows>());
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue { get; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
