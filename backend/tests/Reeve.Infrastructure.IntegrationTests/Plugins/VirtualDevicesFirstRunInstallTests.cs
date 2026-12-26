using System.Net;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Repositories;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Configuration;
using Reeve.Application.Plugins;
using Reeve.Application.Repositories;
using Reeve.Application.Workloads;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Testing;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class VirtualDevicesFirstRunInstallTests
{
    private static readonly Guid AdminUserId = Guid.Parse("aaaa0000-0000-4000-8000-000000000001");
    private const string ManifestJson = "{\"pluginTypeId\":\"virtual-devices\",\"version\":\"0.1.0\"}";

    [Fact]
    public async Task SeedAsync_installs_virtual_devices_from_the_official_index_before_seeding_on_a_fresh_db()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_installs_virtual_devices_from_the_official_index_before_seeding_on_a_fresh_db), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out var officialIndexId, out var repositoryId);

        (await FindVirtualDevicesInstance(dbContext)).Should().BeNull();

        var resourceIndex = Substitute.For<IResourceIndexService>();
        InstallPluginFromRepositoryRequest? capturedRequest = null;

        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        pluginRepo
            .InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Reeve.Application.Configuration.CapabilityCaller.System, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedRequest = call.Arg<InstallPluginFromRepositoryRequest>();
                return Task.FromResult(new InstallPluginFromRepositoryResponse("virtual-devices", "0.1.0"));
            });

        var pluginManagement = Substitute.For<IPluginManagementService>();
        var instanceIdCreated = Guid.Empty;
        pluginManagement
            .CreateInstanceAsync(
                Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Reeve.Application.Configuration.CapabilityCaller.System)
            .Returns(async call =>
            {
                var request = call.Arg<CreatePluginInstanceRequest>();
                var instanceId = Guid.NewGuid();
                instanceIdCreated = instanceId;
                dbContext.PluginInstances.Add(new PluginInstance(instanceId, request.PluginTypeId, request.DisplayName, request.IsEnabled, DateTimeOffset.UtcNow));
                dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(instanceId));
                await dbContext.SaveAllAsync();
                return new PluginInstanceResponse(
                    instanceId, request.PluginTypeId, "Virtual Devices", request.DisplayName, request.IsEnabled,
                    "Unknown", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>(StringComparer.Ordinal));
            });

        var seeder = CreateSeeder(dbContext, resourceIndex, pluginRepo, pluginManagement: pluginManagement);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        await resourceIndex.Received(1).SyncIndexAsync(AdminUserId, officialIndexId, Arg.Any<CancellationToken>());
        await pluginRepo.Received(1).InstallAsync(AdminUserId, repositoryId, Arg.Any<InstallPluginFromRepositoryRequest>(), Reeve.Application.Configuration.CapabilityCaller.System, Arg.Any<CancellationToken>());
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Version.Should().Be("0.1.0");
        capturedRequest.DisplayName.Should().Be("Virtual Devices");
        capturedRequest.IsEnabled.Should().BeTrue();
        capturedRequest.WorkloadConsentAcknowledged.Should().BeTrue();
        capturedRequest.AcknowledgedAnomalies.Should().NotBeNull().And.Contain(PluginAnomalyCodes.UnsignedInstall);

        result.Outcome.Should().Be(DemoSeedOutcome.SimulatorUnavailable);
        await pluginManagement.Received(1).CreateInstanceAsync(
            AdminUserId,
            Arg.Is<CreatePluginInstanceRequest>(request =>
                request.PluginTypeId == "virtual-devices"
                && request.DisplayName == "Virtual Devices"
                && request.IsEnabled),
            Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlyCollection<string>?>(), Reeve.Application.Configuration.CapabilityCaller.System);
        var created = await FindVirtualDevicesInstance(dbContext);
        created.Should().NotBeNull("the seeder creates the instance install no longer mints");
        created!.Id.Should().Be(instanceIdCreated, "the seeder waits on the instance the create returned");
        (await dbContext.PluginInstances.AsNoTracking().CountAsync(p => p.PluginTypeId == "virtual-devices"))
            .Should().Be(1, "exactly one instance of the type may exist — the seed row is the only one created");
    }

    [Fact]
    public async Task SeedAsync_installs_and_creates_the_instance_while_plugin_install_is_switched_off()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_installs_and_creates_the_instance_while_plugin_install_is_switched_off), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out _);
        var switchedOff = DeploymentCapabilities.Off(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall);

        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        pluginRepo
            .InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<Reeve.Application.Configuration.CapabilityCaller>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                switchedOff.Ensure(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall, call.Arg<Reeve.Application.Configuration.CapabilityCaller>(), "Installing is refused.");
                return Task.FromResult(new InstallPluginFromRepositoryResponse("virtual-devices", "0.1.0"));
            });

        var pluginManagement = Substitute.For<IPluginManagementService>();
        pluginManagement
            .CreateInstanceAsync(
                Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<Reeve.Application.Configuration.CapabilityCaller>())
            .Returns(async call =>
            {
                switchedOff.Ensure(Reeve.Application.Configuration.CapabilitySwitches.PluginInstall, call.Arg<Reeve.Application.Configuration.CapabilityCaller>(), "Creating is refused.");
                var request = call.Arg<CreatePluginInstanceRequest>();
                var instanceId = Guid.NewGuid();
                dbContext.PluginInstances.Add(new PluginInstance(instanceId, request.PluginTypeId, request.DisplayName, request.IsEnabled, DateTimeOffset.UtcNow));
                dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(instanceId));
                await dbContext.SaveAllAsync();
                return new PluginInstanceResponse(
                    instanceId, request.PluginTypeId, "Virtual Devices", request.DisplayName, request.IsEnabled,
                    "Unknown", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>(StringComparer.Ordinal));
            });

        var seeder = CreateSeeder(dbContext, Substitute.For<IResourceIndexService>(), pluginRepo, pluginManagement: pluginManagement);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.SimulatorUnavailable, "the install and the instance both went through, and the run reached the simulator");
        (await FindVirtualDevicesInstance(dbContext)).Should().NotBeNull();
    }

    [Fact]
    public async Task SeedAsync_reports_an_install_failed_reason_naming_the_create_when_it_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_reports_an_install_failed_reason_naming_the_create_when_it_throws), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out _);

        var pluginManagement = Substitute.For<IPluginManagementService>();
        pluginManagement
            .CreateInstanceAsync(
                Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Reeve.Application.Configuration.CapabilityCaller.System)
            .Returns<Task<PluginInstanceResponse>>(_ => throw new PluginTypeNotFoundException("virtual-devices"));

        var seeder = CreateSeeder(
            dbContext,
            Substitute.For<IResourceIndexService>(),
            InstallReturning(new InstallPluginFromRepositoryResponse(
                "virtual-devices", "0.1.0")),
            pluginManagement: pluginManagement);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("Creating the virtual-devices plugin instance", "the reason must name the step that failed");
        result.Detail.Should().Contain("Plugin type 'virtual-devices' was not found.", "the underlying reason must survive into the detail");
    }

    [Fact]
    public async Task SeedAsync_reports_a_refused_artifact_as_an_install_failure_naming_the_reason()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_reports_a_refused_artifact_as_an_install_failure_naming_the_reason), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out _);

        var pluginManagement = Substitute.For<IPluginManagementService>();
        var seeder = CreateSeeder(
            dbContext,
            Substitute.For<IResourceIndexService>(),
            InstallReturning(new InstallPluginFromRepositoryResponse(
                "virtual-devices", "0.1.0",
                ArtifactRejectedReason: "echo_mismatch")),
            pluginManagement: pluginManagement);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("echo_mismatch");
        await pluginManagement.DidNotReceive().CreateInstanceAsync(
            Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlyCollection<string>?>(), Reeve.Application.Configuration.CapabilityCaller.System);
    }

    [Fact]
    public async Task SeedAsync_surfaces_an_explicit_install_failed_reason_when_the_index_does_not_advertise_the_plugin()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_surfaces_an_explicit_install_failed_reason_when_the_index_does_not_advertise_the_plugin), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdmin(dbContext);
        SeedOfficialIndex(dbContext, out _);

        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        var seeder = CreateSeeder(dbContext, Substitute.For<IResourceIndexService>(), pluginRepo);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().NotBeNullOrWhiteSpace();
        result.Detail.Should().Contain("virtual-devices");
        await pluginRepo.DidNotReceive().InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<Reeve.Application.Configuration.CapabilityCaller>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SeedAsync_surfaces_an_explicit_install_failed_reason_when_the_index_sync_throws()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_surfaces_an_explicit_install_failed_reason_when_the_index_sync_throws), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out _);

        var resourceIndex = Substitute.For<IResourceIndexService>();
        resourceIndex
            .SyncIndexAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("registry unreachable"));

        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        var seeder = CreateSeeder(dbContext, resourceIndex, pluginRepo);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("registry unreachable");
        await pluginRepo.DidNotReceive().InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Arg.Any<Reeve.Application.Configuration.CapabilityCaller>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SeedAsync_seeds_demo_content_and_assigns_rooms_when_devices_sync_and_the_simulator_is_reachable()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_seeds_demo_content_and_assigns_rooms_when_devices_sync_and_the_simulator_is_reachable), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var (seeder, instanceId, catalog) = ArrangeReachableSeeder(dbContext, new NoOpInputPlugin());

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.Seeded);
        result.DeviceCount.Should().Be(catalog.Length);

        var assigned = await dbContext.LogicalDevices.AsNoTracking()
            .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId))
            .ToListAsync();
        assigned.Should().HaveCount(catalog.Length);
        assigned.Should().NotBeEmpty().And.OnlyContain(d => d.RoomId != null, "every synced device gets its simulator-declared room");

        var roomNames = await dbContext.Rooms.AsNoTracking()
            .Where(r => r.HomeId == SeedIds.HomeId)
            .Select(r => r.Name)
            .ToListAsync();
        roomNames.Should().Contain(["Living Room", "Kitchen", "Bedroom"]);

        var livingRoomId = await dbContext.Rooms.AsNoTracking()
            .Where(r => r.HomeId == SeedIds.HomeId && r.Name == "Living Room")
            .Select(r => r.Id)
            .SingleAsync();
        var livingDeviceRoomId = await dbContext.LogicalDevices.AsNoTracking()
            .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId && s.ExternalId == "vd-living-lamp"))
            .Select(d => d.RoomId)
            .SingleAsync();
        livingDeviceRoomId.Should().Be(livingRoomId, "vd-living-lamp is assigned the 'Living Room' the simulator declared for it");
    }

    [Fact]
    public async Task SeedAsync_tolerates_a_failing_resync_nudge_and_still_seeds_from_session_discovered_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_tolerates_a_failing_resync_nudge_and_still_seeds_from_session_discovered_devices), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var (seeder, _, catalog) = ArrangeReachableSeeder(dbContext, new ThrowingResyncPlugin());

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.Seeded);
        result.DeviceCount.Should().Be(catalog.Length);
    }

    [Fact]
    public async Task SeedAsync_reports_a_hung_simulator_as_unavailable_with_a_reason()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_reports_a_hung_simulator_as_unavailable_with_a_reason), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var (seeder, _, _) = ArrangeReachableSeeder(
            dbContext, new NoOpInputPlugin(), httpFactory: new HangingHttpClientFactory(), simulatorCallTimeout: TimeSpan.FromMilliseconds(200));

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.SimulatorUnavailable);
        result.Detail.Should().Contain("did not answer", "the operator is told the simulator timed out, not handed a generic failure");
    }

    [Fact]
    public async Task SeedAsync_propagates_the_callers_cancellation_while_the_simulator_hangs()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_propagates_the_callers_cancellation_while_the_simulator_hangs), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var (seeder, _, _) = ArrangeReachableSeeder(
            dbContext, new NoOpInputPlugin(), httpFactory: new HangingHttpClientFactory(), simulatorCallTimeout: TimeSpan.FromMinutes(10));
        using var aborted = new CancellationTokenSource();
        aborted.CancelAfter(TimeSpan.FromMilliseconds(200));

        var act = () => seeder.SeedAsync(DemoTarget(), aborted.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a cancelled caller is not a simulator failure");
    }

    [Fact]
    public async Task SeedAsync_refuses_to_install_when_the_workload_preflight_names_a_blocker()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_refuses_to_install_when_the_workload_preflight_names_a_blocker), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out var repositoryId);
        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        var preflight = Substitute.For<IDemoWorkloadPreflight>();
        preflight.FindBlockerAsync(repositoryId, "0.1.0", Arg.Any<CancellationToken>())
            .Returns("StorageClass '(cluster default)' not found on the cluster.");

        var seeder = CreateSeeder(dbContext, Substitute.For<IResourceIndexService>(), pluginRepo, preflight: preflight);
        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PreflightFailed);
        result.Detail.Should().Contain("StorageClass");
        await pluginRepo.DidNotReceiveWithAnyArgs().InstallAsync(default, default, default!, default);
        (await FindVirtualDevicesInstance(dbContext)).Should().BeNull("a workload that cannot come up is never deployed");
    }

    [Fact]
    public async Task SeedAsync_waits_on_an_existing_instances_workload_and_names_its_state_when_it_never_comes_up()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_waits_on_an_existing_instances_workload_and_names_its_state_when_it_never_comes_up), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var (seeder, _, _) = ArrangeReachableSeeder(
            dbContext, new NoOpInputPlugin(),
            workload: id => DeployingWorkload(id, "PersistentVolumeClaim simulator-data is Pending"),
            workloadHealthTimeout: TimeSpan.Zero);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.WorkloadNotHealthy, "the simulator is never called before its workload is healthy");
        result.Detail.Should().Contain("simulator is Deploying").And.Contain("PersistentVolumeClaim simulator-data is Pending");
    }

    [Fact]
    public async Task SeedAsync_creates_the_instance_of_an_installed_type_without_installing_it_again()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_creates_the_instance_of_an_installed_type_without_installing_it_again), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out var repositoryId);
        dbContext.PluginInstallations.Add(new PluginInstallation(repositoryId, "virtual-devices", "0.1.0", AdminUserId, DateTimeOffset.UtcNow));
        dbContext.SaveAll();
        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        var resourceIndex = Substitute.For<IResourceIndexService>();
        var preflight = PassingPreflight();
        var pluginManagement = Substitute.For<IPluginManagementService>();
        pluginManagement
            .CreateInstanceAsync(
                Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Reeve.Application.Configuration.CapabilityCaller.System)
            .Returns(async call =>
            {
                var request = call.Arg<CreatePluginInstanceRequest>();
                var instanceId = Guid.NewGuid();
                dbContext.PluginInstances.Add(new PluginInstance(instanceId, request.PluginTypeId, request.DisplayName, request.IsEnabled, DateTimeOffset.UtcNow));
                dbContext.Workloads().WorkloadInstances.Add(HealthyWorkload(instanceId));
                await dbContext.SaveAllAsync();
                return new PluginInstanceResponse(
                    instanceId, request.PluginTypeId, "Virtual Devices", request.DisplayName, request.IsEnabled,
                    "Unknown", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>(StringComparer.Ordinal));
            });

        var seeder = CreateSeeder(dbContext, resourceIndex, pluginRepo, pluginManagement: pluginManagement, preflight: preflight);
        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        await pluginRepo.DidNotReceiveWithAnyArgs().InstallAsync(default, default, default!, default);
        await resourceIndex.DidNotReceiveWithAnyArgs().SyncIndexAsync(default, default, default);
        await preflight.Received(1).FindBlockerAsync(repositoryId, "0.1.0", Arg.Any<CancellationToken>());
        await pluginManagement.ReceivedWithAnyArgs(1).CreateInstanceAsync(default, default!, default, default);
        result.Outcome.Should().Be(DemoSeedOutcome.SimulatorUnavailable, "the run went past install and create to the simulator");
    }

    [Fact]
    public async Task SeedAsync_waits_on_an_existing_instance_whose_workload_is_not_created_yet()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_waits_on_an_existing_instance_whose_workload_is_not_created_yet), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var (seeder, _, _) = ArrangeReachableSeeder(
            dbContext, new NoOpInputPlugin(), workload: _ => null, workloadHealthTimeout: TimeSpan.Zero);

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.WorkloadNotHealthy, "the simulator is never called before it has a workload");
        result.Detail.Should().Contain("has no workload yet");
    }

    [Fact]
    public async Task The_preflight_does_not_answer_ready_for_an_instance_whose_workload_is_not_created_yet()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(The_preflight_does_not_answer_ready_for_an_instance_whose_workload_is_not_created_yet), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        dbContext.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), "virtual-devices", "Virtual Devices", true, DateTimeOffset.UtcNow));
        dbContext.SaveAll();
        var preflight = new DemoContentPreflight(
            dbContext, WorkloadsTestContext.For(dbContext), Substitute.For<IResourceIndexService>(),
            Substitute.For<IFeatureConfig<IndexesConfig>>(), PassingPreflight(),
            Reeve.Application.Versioning.HostRuntimeVersion.Current,
            () => throw new InvalidOperationException("The pools are not asked while an instance exists."),
            NullLogger<DemoContentPreflight>.Instance);

        var response = await preflight.CheckAsync(CancellationToken.None);

        response.Ready.Should().BeFalse();
        response.Reason.Should().Contain("has not been created yet");
    }

    [Fact]
    public async Task SeedAsync_names_the_refusal_when_this_replica_refused_the_installed_types_artifact()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_names_the_refusal_when_this_replica_refused_the_installed_types_artifact), ensureCreated: false);
        var (seeder, pluginManagement) = ArrangeInstalledTypeWhoseCreateThrows(
            dbContext,
            new PluginTypeNotRunnableHereException("virtual-devices"),
            RuntimeStateWithRegistrationRefusal("echo_mismatch"));

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("refused to load it: echo_mismatch");
        await pluginManagement.ReceivedWithAnyArgs(1).CreateInstanceAsync(default, default!, default, default);
    }

    [Fact]
    public async Task SeedAsync_says_restart_when_the_installed_type_is_not_loaded_on_this_replica()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_says_restart_when_the_installed_type_is_not_loaded_on_this_replica), ensureCreated: false);
        var (seeder, _) = ArrangeInstalledTypeWhoseCreateThrows(
            dbContext,
            new PluginTypeNotLoadedException("virtual-devices"),
            EmptyRuntimeState());

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("not active on this replica").And.Contain("restart");
    }

    [Fact]
    public async Task SeedAsync_seeds_when_the_start_answers_running_although_the_dispatch_view_does_not_name_the_instance()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_seeds_when_the_start_answers_running_although_the_dispatch_view_does_not_name_the_instance), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var pluginManager = Substitute.For<IPluginInstanceManager>();
        var (seeder, instanceId, catalog) = ArrangeReachableSeeder(dbContext, plugin: null, pluginManager);
        pluginManager.StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new CallResult.Ok("0.10.0"));

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.Seeded);
        result.DeviceCount.Should().Be(catalog.Length);
    }

    [Fact]
    public async Task SeedAsync_reports_not_running_when_the_start_does_not_run_the_instance()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_reports_not_running_when_the_start_does_not_run_the_instance), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        var pluginManager = Substitute.For<IPluginInstanceManager>();
        var (seeder, instanceId, _) = ArrangeReachableSeeder(dbContext, plugin: null, pluginManager);
        pluginManager.StartInstanceWithResultAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new CallResult.NotStarted(NotStartedReason.RowDisabled));

        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginNotRunning);
        result.Describe().Should().Contain("disabled", "the operator is told why the instance does not run");
        (await dbContext.LogicalDevices.AsNoTracking()
                .Where(d => d.Sources.Any(s => s.PluginInstanceId == instanceId))
                .AllAsync(d => d.RoomId == null))
            .Should().BeTrue("no content is written for an instance that does not run");
    }

    [Fact]
    public async Task SeedAsync_installs_from_the_declared_official_index_the_repository_the_stored_one_still_owns()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_installs_from_the_declared_official_index_the_repository_the_stored_one_still_owns), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out var repositoryId);
        var declared = DeclaredOfficialIndex(enabled: true);
        var resourceIndex = Substitute.For<IResourceIndexService>();
        var pluginRepo = RefusingInstall();

        var seeder = CreateSeeder(dbContext, resourceIndex, pluginRepo, indexes: Managed(declared));
        await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        await resourceIndex.Received(1).SyncIndexAsync(AdminUserId, declared.Id, Arg.Any<CancellationToken>());
        await pluginRepo.Received(1).InstallAsync(
            AdminUserId, repositoryId, Arg.Any<InstallPluginFromRepositoryRequest>(),
            CapabilityCaller.System, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SeedAsync_takes_the_stored_official_index_that_owns_the_repositories_over_an_empty_duplicate()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_takes_the_stored_official_index_that_owns_the_repositories_over_an_empty_duplicate), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedOfficialIndex(dbContext, out _);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out var owningIndexId, out _);
        var resourceIndex = Substitute.For<IResourceIndexService>();

        var seeder = CreateSeeder(dbContext, resourceIndex, RefusingInstall());
        await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        await resourceIndex.Received(1).SyncIndexAsync(AdminUserId, owningIndexId, Arg.Any<CancellationToken>());
    }

    private static IPluginRepositoryService RefusingInstall()
    {
        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        pluginRepo
            .InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), CapabilityCaller.System, Arg.Any<CancellationToken>())
            .Returns<Task<InstallPluginFromRepositoryResponse>>(_ => throw new InvalidOperationException("the run stops at the install"));
        return pluginRepo;
    }

    [Fact]
    public async Task SeedAsync_says_not_configured_when_the_declared_official_index_is_disabled()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_says_not_configured_when_the_declared_official_index_is_disabled), ensureCreated: false);
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out _);
        var resourceIndex = Substitute.For<IResourceIndexService>();

        var seeder = CreateSeeder(
            dbContext, resourceIndex, Substitute.For<IPluginRepositoryService>(),
            indexes: Managed(DeclaredOfficialIndex(enabled: false)));
        var result = await seeder.SeedAsync(DemoTarget(), CancellationToken.None);

        result.Outcome.Should().Be(DemoSeedOutcome.PluginInstallFailed);
        result.Detail.Should().Contain("not configured");
        await resourceIndex.DidNotReceiveWithAnyArgs().SyncIndexAsync(default, default, default);
    }

    private static IndexConfig DeclaredOfficialIndex(bool enabled) =>
        new(Guid.NewGuid(), "Reeve Official Index", SeedIds.OfficialIndexUrl, "main", 100, enabled, null, "official", null);

    private static IFeatureConfig<IndexesConfig> Managed(params IndexConfig[] declared)
    {
        var indexes = Substitute.For<IFeatureConfig<IndexesConfig>>();
        indexes.IsManaged.Returns(true);
        indexes.TryGet().Returns(new IndexesConfig(declared));
        return indexes;
    }

    [Theory]
    [InlineData(0, -1, false, false)]
    [InlineData(3, -1, false, false)]
    [InlineData(7, 3, false, false)]
    [InlineData(3, 3, false, true)]
    [InlineData(0, 0, false, false)]
    [InlineData(2, 5, true, true)]
    public void HasDeviceCountSettled_stops_only_on_a_stable_nonzero_count_or_the_deadline(int current, int previous, bool deadline, bool expected)
    {
        VirtualDevicesDemoContentSeeder.HasDeviceCountSettled(current, previous, deadline).Should().Be(expected);
    }

    private static (VirtualDevicesDemoContentSeeder Seeder, Guid InstanceId, (string SourceId, string Type, string Room)[] Catalog) ArrangeReachableSeeder(
        ReeveDbContext dbContext, IInputPlugin? plugin,
        IPluginInstanceManager? pluginManager = null,
        IHttpClientFactory? httpFactory = null, TimeSpan? simulatorCallTimeout = null,
        Func<Guid, WorkloadInstance?>? workload = null, TimeSpan? workloadHealthTimeout = null)
    {
        SeedAdmin(dbContext);

        var instanceId = Guid.NewGuid();
        dbContext.PluginInstances.Add(new PluginInstance(instanceId, "virtual-devices", "Virtual Devices", true, DateTimeOffset.UtcNow));
        dbContext.SaveAll();

        var now = DateTimeOffset.UtcNow;
        var catalog = new[]
        {
            ("vd-living-lamp", "light", "Living Room"),
            ("vd-kitchen-plug", "switch", "Kitchen"),
            ("vd-bedroom-sensor", "sensor", "Bedroom"),
        };
        foreach (var (sourceId, type, _) in catalog)
        {
            var source = new DeviceSource(instanceId, sourceId, type, null, now);
            dbContext.DeviceSources.Add(source);
            dbContext.SaveAll();
            dbContext.LogicalDevices.Add(new LogicalDevice(Guid.NewGuid(), type, sourceId, roomId: null, source, now));
        }
        dbContext.SaveAll();

        if ((workload ?? HealthyWorkload)(instanceId) is { } workloadRow)
        {
            dbContext.Workloads().WorkloadInstances.Add(workloadRow);
            dbContext.SaveAll();
        }

        pluginManager ??= Substitute.For<IPluginInstanceManager>();
        pluginManager.GetInputPlugin(instanceId).Returns(plugin);

        var devicesJson = "[" + string.Join(",", catalog.Select(c => $"{{\"sourceId\":\"{c.Item1}\",\"room\":\"{c.Item3}\"}}")) + "]";
        httpFactory ??= new RoutingHttpClientFactory(devicesJson);

        var seeder = CreateSeeder(
            dbContext,
            Substitute.For<IResourceIndexService>(),
            Substitute.For<IPluginRepositoryService>(),
            httpFactory,
            pluginManager,
            simulatorCallTimeout: simulatorCallTimeout,
            workloadHealthTimeout: workloadHealthTimeout);

        return (seeder, instanceId, catalog);
    }

    private static VirtualDevicesDemoContentSeeder CreateSeeder(
        ReeveDbContext dbContext,
        IResourceIndexService resourceIndex,
        IPluginRepositoryService pluginRepo,
        IHttpClientFactory? httpFactory = null,
        IPluginInstanceManager? pluginManager = null,
        IPluginManagementService? pluginManagement = null,
        IDemoWorkloadPreflight? preflight = null,
        TimeSpan? simulatorCallTimeout = null,
        TimeSpan? workloadHealthTimeout = null,
        IPluginRuntimeState? runtimeState = null,
        IFeatureConfig<IndexesConfig>? indexes = null)
    {
        indexes ??= Substitute.For<IFeatureConfig<IndexesConfig>>();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var contentBuilder = new DemoContentBuilder(dbContext, dbContext.WorkflowStore(), WorkflowContextForTests.TransactionFor(dbContext), clock, WorkflowContextForTests.DraftPublisherFor(dbContext, DemoContentBuilderTests.DemoBlocks()), new ReeveWorkflow.Core.Hosting.WorkflowDefinitionSecrets(DemoContentBuilderTests.DemoBlocks(), null), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), NSubstitute.Substitute.For<Reeve.Application.Automations.IAutomationService>(), NullLogger<DemoContentBuilder>.Instance);
        return new VirtualDevicesDemoContentSeeder(
            dbContext,
            WorkloadsTestContext.For(dbContext),
            httpFactory ?? new StubHttpClientFactory(HttpStatusCode.ServiceUnavailable),
            pluginManager ?? Substitute.For<IPluginInstanceManager>(),
            resourceIndex,
            indexes,
            new ManagedIndexRows(
                dbContext, indexes,
                new ResourceIndexMaterializationService(
                    dbContext, new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions())), clock,
                    Substitute.For<IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance,
                    Substitute.For<IObjectStorageProvider>()),
                clock),
            pluginRepo,
            pluginManagement ?? Substitute.For<IPluginManagementService>(),
            contentBuilder,
            preflight ?? PassingPreflight(),
            runtimeState ?? EmptyRuntimeState(),
            Reeve.Application.Versioning.HostRuntimeVersion.Current,
            NullLogger<VirtualDevicesDemoContentSeeder>.Instance)
        {
            SimulatorCallTimeout = simulatorCallTimeout ?? VirtualDevicesDemoContentSeeder.DefaultSimulatorCallTimeout,
            WorkloadHealthTimeout = workloadHealthTimeout ?? VirtualDevicesDemoContentSeeder.DefaultWorkloadHealthTimeout,
        };
    }

    private static IDemoWorkloadPreflight PassingPreflight()
    {
        var preflight = Substitute.For<IDemoWorkloadPreflight>();
        preflight.FindBlockerAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((string?)null);
        return preflight;
    }

    private static (VirtualDevicesDemoContentSeeder Seeder, IPluginManagementService PluginManagement) ArrangeInstalledTypeWhoseCreateThrows(
        ReeveDbContext dbContext, Exception createFailure, IPluginRuntimeState runtimeState)
    {
        TestDbContextFactory.MigrateEveryChain(dbContext);
        SeedAdminAndIndexWithVirtualDevicesRepo(dbContext, out _, out var repositoryId);
        dbContext.PluginInstallations.Add(new PluginInstallation(repositoryId, "virtual-devices", "0.1.0", AdminUserId, DateTimeOffset.UtcNow));
        dbContext.SaveAll();
        var pluginManagement = Substitute.For<IPluginManagementService>();
        pluginManagement
            .CreateInstanceAsync(
                Arg.Any<Guid>(), Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Reeve.Application.Configuration.CapabilityCaller.System)
            .Returns<Task<PluginInstanceResponse>>(_ => throw createFailure);
        var seeder = CreateSeeder(
            dbContext, Substitute.For<IResourceIndexService>(), Substitute.For<IPluginRepositoryService>(),
            pluginManagement: pluginManagement, runtimeState: runtimeState);
        return (seeder, pluginManagement);
    }

    private static IPluginRuntimeState EmptyRuntimeState() => RuntimeState([]);

    private static IPluginRuntimeState RuntimeStateWithRegistrationRefusal(string reason) =>
        RuntimeState([new FaultOccurrences(
            new OccurrenceKey("replica-a", Guid.NewGuid(), new FaultSubject.Registration("virtual-devices"), "0.1.0"),
            "virtual-devices", FirstSequence: 1, LatestSequence: 1, Count: 1, reason, DateTimeOffset.UtcNow)]);

    private static IPluginRuntimeState RuntimeState(IReadOnlyList<FaultOccurrences> occurrences)
    {
        var state = Substitute.For<IPluginRuntimeState>();
        state.Read(Arg.Any<string>()).Returns(call => new TypeRuntimeState(
            call.Arg<string>(), occurrences));
        return state;
    }

    private static DemoContentTarget DemoTarget() =>
        new(HomeId: SeedIds.HomeId, OwnerUserId: AdminUserId, WorkflowOwnerUserId: AdminUserId, ManageFavorites: false);

    private static IPluginRepositoryService InstallReturning(InstallPluginFromRepositoryResponse response)
    {
        var pluginRepo = Substitute.For<IPluginRepositoryService>();
        pluginRepo
            .InstallAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<InstallPluginFromRepositoryRequest>(), Reeve.Application.Configuration.CapabilityCaller.System, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(response));
        return pluginRepo;
    }

    private static Task<PluginInstance?> FindVirtualDevicesInstance(ReeveDbContext dbContext) =>
        Task.FromResult(dbContext.PluginInstances.AsNoTracking().FirstOrDefault(p => p.PluginTypeId == "virtual-devices"));

    private static WorkloadInstance HealthyWorkload(Guid pluginInstanceId)
    {
        var now = DateTimeOffset.UtcNow;
        var wl = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "virtual-devices", "simulator", now);
        wl.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, now);
        wl.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, now);
        return wl;
    }

    private static WorkloadInstance DeployingWorkload(Guid pluginInstanceId, string message)
    {
        var now = DateTimeOffset.UtcNow;
        var wl = WorkloadInstance.Create(Guid.NewGuid(), pluginInstanceId, "virtual-devices", "simulator", now);
        wl.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, message, now);
        return wl;
    }

    private static void SeedAdmin(ReeveDbContext dbContext)
    {
        dbContext.Users.Add(new User(AdminUserId, "admin", "Administrator", null, UserStatus.Active, isBuiltInAdministrator: true));
        dbContext.SaveAll();
    }

    private static void SeedOfficialIndex(ReeveDbContext dbContext, out Guid indexId)
    {
        indexId = Guid.NewGuid();
        dbContext.ResourceIndexes.Add(new ResourceIndex(
            indexId,
            "Reeve Official Index",
            "https://raw.githubusercontent.com/reeve-iot/reeve-index/main/index.json",
            "main",
            priority: 100,
            credentialId: null,
            AdminUserId,
            DateTimeOffset.UtcNow));
        dbContext.SaveAll();
    }

    private static void SeedAdminAndIndexWithVirtualDevicesRepo(ReeveDbContext dbContext, out Guid officialIndexId, out Guid repositoryId)
    {
        SeedAdmin(dbContext);
        SeedOfficialIndex(dbContext, out officialIndexId);

        repositoryId = Guid.NewGuid();
        dbContext.PluginRepositories.Add(new PluginRepository(
            repositoryId,
            "ghcr.io/reeve-iot/reeve-plugin-virtual-devices",
            "Virtual Devices",
            null,
            isEnabled: true,
            PluginRepositoryProvider.Oci,
            AdminUserId,
            DateTimeOffset.UtcNow,
            credentialId: null,
            ownerIndexId: officialIndexId));

        dbContext.PluginRepositoryReleases.Add(new PluginRepositoryRelease(
            Guid.NewGuid(),
            repositoryId,
            "0.1.0",
            DateTimeOffset.UtcNow,
            ManifestJson,
            "oci://ghcr.io/reeve-iot/reeve-plugin-virtual-devices:0.1.0",
            new string('a', 64),
            isYanked: false,
            DateTimeOffset.UtcNow));
        dbContext.SaveAll();
    }

    private sealed class StubHttpClientFactory(HttpStatusCode status) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(status));

        private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class HangingHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HangingHandler());

        private sealed class HangingHandler : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("unreachable");
            }
        }
    }

    private sealed class RoutingHttpClientFactory(string devicesJson) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new RoutingHandler(devicesJson));

        private sealed class RoutingHandler(string devicesJson) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Post && path.EndsWith("api/seed", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                }

                if (request.Method == HttpMethod.Get && path.EndsWith("api/devices", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(devicesJson, Encoding.UTF8, "application/json"),
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        }
    }

    private sealed class NoOpInputPlugin : IInputPlugin
    {
        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingResyncPlugin : IInputPlugin
    {
        public Task TriggerResyncAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("resync is unavailable on the session plane");
        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
