using Reeve.Infrastructure.Cameras.MediaPlane;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Applications;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Reeve.Workloads.Domain;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Domain.Permissions;

namespace Reeve.Infrastructure.IntegrationTests.Applications;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadApplicationServiceTests
{
    private const string TypeId = "matter-bridge";
    private const string Version = "9.9.9";
    private const string Fingerprint = "requirements-fingerprint";

    private static readonly Guid ActorId = Guid.Parse("7d1c0e4f-3a52-4f7b-9c1d-2b6a8e0f4c11");

    private readonly ApplicationTypeCatalog catalog = new(Version);
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();
    private readonly IWorkloadLifecycleService lifecycle = Substitute.For<IWorkloadLifecycleService>();
    private readonly IWorkloadInstanceRepository workloadInstances = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadGroupRepository groups = Substitute.For<IWorkloadGroupRepository>();
    private readonly IApplicationConsentEnforcer enforcer = Substitute.For<IApplicationConsentEnforcer>();
    private readonly IDeploymentCapabilities capabilities = Substitute.For<IDeploymentCapabilities>();
    private readonly ISystemClock clock = Substitute.For<ISystemClock>();
    private readonly IWorkloadInstallPreviewService preview = Substitute.For<IWorkloadInstallPreviewService>();
    private readonly IWorkloadUpdateInitiator updates = Substitute.For<IWorkloadUpdateInitiator, IWorkloadUpdateCohortInitiator>();
    private readonly IActiveWorkloadIntentProvider activeIntents = Substitute.For<IActiveWorkloadIntentProvider>();
    private readonly IWorkloadUpdateIntentRepository intents = Substitute.For<IWorkloadUpdateIntentRepository>();
    private readonly IAttachmentPinBuilder pins = Substitute.For<IAttachmentPinBuilder>();
    private readonly IWorkloadReconcileNudge reconcileNudge = Substitute.For<IWorkloadReconcileNudge>();

    public WorkloadApplicationServiceTests()
    {
        clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(true);
        workloadInstances.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<WorkloadInstance>());
        workloadInstances.ListByStateAsync(Arg.Any<WorkloadInstanceState>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<WorkloadInstance>());
        lifecycle.MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadMaterializeResult.Materialized);
        pins.PinsAsync(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, WorkloadAttachmentPin>() as IReadOnlyDictionary<string, WorkloadAttachmentPin>);
        var type = catalog.Find(TypeId)!;
        var required = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            type.Deployment, null, DockerProvider.Descriptor).Workloads;
        requirements.ForInstallAsync(Arg.Any<WorkloadInstallRequirementsQuery>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = required,
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = Fingerprint,
            }));
    }

    [Fact]
    public async Task A_deploy_records_the_consent_it_was_given_and_materializes_the_application_as_its_owner()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_records_the_consent_it_was_given_and_materializes_the_application_as_its_owner));

        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        await lifecycle.Received(1).MaterializeAsync(
            Arg.Is<WorkloadGroupInstall>(install => install.GroupInstanceId == deployed.Id
                && install.GroupId == TypeId
                && install.SourceKey == ApplicationManifestSource.SourceKey
                && install.Version == Version
                && install.RequirementsFingerprint == Fingerprint),
            Arg.Any<CancellationToken>());
        var stored = await db.WorkloadApplications.AsNoTracking().SingleAsync();
        stored.Id.Should().Be(deployed.Id);
        stored.DisplayName.Should().Be("Matter bridge");
        stored.IsEnabled.Should().BeTrue();
        stored.DeployedByUserId.Should().Be(ActorId);
        stored.ConsentedProfile.Workloads.Should().ContainKey("matter-bridge");
        (await db.WorkloadApplicationReleases.AsNoTracking().SingleAsync()).Version.Should().Be(Version);
    }

    [Fact]
    public async Task A_deploy_stores_each_workloads_parameters_before_the_reconciler_is_nudged()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_stores_each_workloads_parameters_before_the_reconciler_is_nudged));
        var row = Guid.NewGuid();
        workloadInstances.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => [Row(row, call.Arg<Guid>())]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["deviceName"] = "Office bridge",
            ["notDeclared"] = "dropped",
        };

        await Service(db).DeployAsync(
            ActorId, TypeId, new ApplicationDeployRequest { RequirementsFingerprint = Fingerprint, Parameters = values },
            CancellationToken.None);

        await lifecycle.Received(1).MaterializeAsync(
            Arg.Is<WorkloadGroupInstall>(install => install.SuppressReconcileNudge), Arg.Any<CancellationToken>());
        await lifecycle.Received(1).SetParametersAsync(
            row,
            Arg.Is<IReadOnlyDictionary<string, string?>>(stored =>
                stored["deviceName"] == "Office bridge" && !stored.ContainsKey("notDeclared")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Two_simultaneous_deploys_of_a_single_type_leave_one_owner_and_one_set_of_workloads()
    {
        var name = nameof(Two_simultaneous_deploys_of_a_single_type_leave_one_owner_and_one_set_of_workloads);
        await using var here = TestDbContextFactory.Create(name);
        await using var there = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
        var bothPassedTheFirstCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        pins.PinsAsync(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref arrived) == 2)
                {
                    bothPassedTheFirstCheck.SetResult();
                }

                await bothPassedTheFirstCheck.Task;
                return (IReadOnlyDictionary<string, WorkloadAttachmentPin>)new Dictionary<string, WorkloadAttachmentPin>();
            });

        var deploys = new[] { here, there }
            .Select(db => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None))
            .ToArray();
        await Task.WhenAll(deploys).ContinueWith(_ => { }, TaskScheduler.Default);

        var deployed = deploys.Should().ContainSingle(deploy => deploy.IsCompletedSuccessfully).Which.Result;
        deploys.Single(deploy => deploy.IsFaulted).Exception!.InnerException.Should().BeOfType<ApplicationRefusedException>()
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
        await lifecycle.Received(1).MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
        (await here.WorkloadApplications.AsNoTracking().SingleAsync()).Id.Should().Be(deployed.Id);
    }

    [Fact]
    public async Task A_deploy_records_the_owner_before_the_workloads_exist()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_records_the_owner_before_the_workloads_exist));
        var owned = false;
        lifecycle.MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var id = call.Arg<WorkloadGroupInstall>().GroupInstanceId;
                owned = await db.WorkloadApplications.AsNoTracking().AnyAsync(application => application.Id == id);
                return WorkloadMaterializeResult.Materialized;
            });

        await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        owned.Should().BeTrue();
    }

    [Fact]
    public async Task A_deploy_whose_caller_left_while_the_workloads_were_written_leaves_no_owner()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_whose_caller_left_while_the_workloads_were_written_leaves_no_owner));
        using var request = new CancellationTokenSource();
        lifecycle.MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>())
            .Returns<WorkloadMaterializeResult>(_ =>
            {
                request.Cancel();
                throw new OperationCanceledException(request.Token);
            });

        var deploy = () => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), request.Token);

        await deploy.Should().ThrowAsync<OperationCanceledException>();
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task An_application_without_workloads_is_listed_and_removed()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_application_without_workloads_is_listed_and_removed));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        var listed = await Service(db).ListAsync(CancellationToken.None);
        await Service(db).RemoveAsync(ActorId, deployed.Id, purgeData: false, CancellationToken.None);

        listed.Should().ContainSingle().Which.Workloads.Should().BeEmpty();
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_an_application_whose_terminating_workload_keeps_another_data_choice_keeps_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_an_application_whose_terminating_workload_keeps_another_data_choice_keeps_it));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);
        var purging = Row(Guid.NewGuid(), deployed.Id);
        purging.SetRetention(WorkloadRetention.PurgeAll, clock.UtcNow);
        purging.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, clock.UtcNow);
        WorkloadInstance[] rows = [purging];
        workloadInstances.ListByPluginInstanceAsync(deployed.Id, Arg.Any<CancellationToken>()).Returns(rows);

        var remove = () => Service(db).RemoveAsync(ActorId, deployed.Id, purgeData: false, CancellationToken.None);

        (await remove.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.WorkloadApplications.AnyAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_an_application_whose_workloads_are_marked_as_asked_removes_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_an_application_whose_workloads_are_marked_as_asked_removes_it));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);
        var purging = Row(Guid.NewGuid(), deployed.Id);
        purging.SetRetention(WorkloadRetention.PurgeAll, clock.UtcNow);
        purging.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, null, clock.UtcNow);
        WorkloadInstance[] rows = [purging];
        workloadInstances.ListByPluginInstanceAsync(deployed.Id, Arg.Any<CancellationToken>()).Returns(rows);

        await Service(db).RemoveAsync(ActorId, deployed.Id, purgeData: true, CancellationToken.None);

        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_preview_without_a_provider_renders_for_the_effective_one()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_preview_without_a_provider_renders_for_the_effective_one));
        preview.GetDeploymentConsentPreviewAsync(
                Arg.Any<DeploymentManifest>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadConsentPreviewResponse { Ok = false, Error = "stop here" });

        await Service(db).PreviewAsync(TypeId, new ApplicationPreviewRequest(), CancellationToken.None);

        await preview.Received(1).GetDeploymentConsentPreviewAsync(
            Arg.Any<DeploymentManifest>(), TypeId, Version,
            Arg.Any<IReadOnlyDictionary<string, string?>>(), DockerProvider.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Removing_an_application_whose_workload_was_not_torn_down_keeps_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_an_application_whose_workload_was_not_torn_down_keeps_it));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);
        WorkloadInstance[] running = [Row(Guid.NewGuid(), deployed.Id)];
        workloadInstances.ListByPluginInstanceAsync(deployed.Id, Arg.Any<CancellationToken>()).Returns(running);

        var remove = () => Service(db).RemoveAsync(ActorId, deployed.Id, purgeData: true, CancellationToken.None);

        (await remove.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.WorkloadApplications.AnyAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task A_deploy_reviewed_under_other_requirements_is_refused_and_writes_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_reviewed_under_other_requirements_is_refused_and_writes_nothing));

        var deploy = () => Service(db).DeployAsync(ActorId, TypeId, Request("an-older-review"), CancellationToken.None);

        (await deploy.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.RequirementsChanged);
        await lifecycle.DidNotReceive().MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_deploy_that_needs_the_host_network_is_refused_while_privileged_installs_are_switched_off()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_that_needs_the_host_network_is_refused_while_privileged_installs_are_switched_off));
        capabilities.IsOn(CapabilitySwitches.PrivilegedInstall).Returns(false);

        var deploy = () => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        await deploy.Should().ThrowAsync<CapabilitySwitchedOffException>();
        await lifecycle.DidNotReceive().MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_deploy_the_library_refuses_leaves_no_application_behind()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_the_library_refuses_leaves_no_application_behind));
        lifecycle.MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadMaterializeResult.Refused(WorkloadMaterializeOutcome.PreconditionFailed, "The fabric volume does not fit."));

        var deploy = () => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        (await deploy.Should().ThrowAsync<ApplicationRefusedException>())
            .WithMessage("The fabric volume does not fit.");
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_deploy_with_a_name_too_long_materializes_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_with_a_name_too_long_materializes_nothing));

        var deploy = () => Service(db).DeployAsync(
            ActorId, TypeId,
            new ApplicationDeployRequest
            {
                RequirementsFingerprint = Fingerprint,
                DisplayName = new string('b', WorkloadApplication.DisplayNameMaxLength + 1),
            },
            CancellationToken.None);

        await deploy.Should().ThrowAsync<ArgumentException>();
        await lifecycle.DidNotReceive().MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_deploy_whose_parameters_could_not_be_stored_records_no_application()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_whose_parameters_could_not_be_stored_records_no_application));
        workloadInstances.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => [Row(Guid.NewGuid(), call.Arg<Guid>())]);
        lifecycle.SetParametersAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("The parameters could not be encrypted."));

        var deploy = () => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        await deploy.Should().ThrowAsync<InvalidOperationException>();
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_deploy_tells_the_reconciler_once_the_application_is_committed()
    {
        var name = nameof(A_deploy_tells_the_reconciler_once_the_application_is_committed);
        await using var db = TestDbContextFactory.Create(name);
        await using var observer = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
        var committedWhenTold = false;
        reconcileNudge.NudgeAllAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ => committedWhenTold = await observer.WorkloadApplications.AsNoTracking().AnyAsync());

        await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        committedWhenTold.Should().BeTrue();
    }

    [Fact]
    public async Task A_plugin_pool_deploy_whose_parameters_could_not_be_stored_leaves_no_pool_and_no_application()
    {
        var name = nameof(A_plugin_pool_deploy_whose_parameters_could_not_be_stored_leaves_no_pool_and_no_application);
        await using var db = TestDbContextFactory.Create(name);
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        workloadInstances.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => [WorkloadInstance.Create(
                Guid.NewGuid(), call.Arg<Guid>(), PluginPoolApplication.TypeId,
                catalog.Find(PluginPoolApplication.TypeId)!.Deployment.Workloads[0].Id, clock.UtcNow)]);
        lifecycle.SetParametersAsync(Arg.Any<Guid>(), Arg.Any<IReadOnlyDictionary<string, string?>>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new WorkloadParameterValidationException("The volume is not kept."));
        var applicationId = Guid.NewGuid();

        var deploy = () => Service(db).DeployPluginPoolAsync(
            ActorId, applicationId, Request(Fingerprint), _ => PoolRowAsync(db, applicationId), CancellationToken.None);

        await deploy.Should().ThrowAsync<WorkloadParameterValidationException>();
        await using var observer = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
        (await observer.PluginPools.AsNoTracking().AnyAsync(pool => pool.ApplicationId == applicationId)).Should().BeFalse();
        (await observer.WorkloadApplications.AsNoTracking().AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_deploy_at_a_version_another_deploy_recorded_keeps_that_record()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deploy_at_a_version_another_deploy_recorded_keeps_that_record));
        db.WorkloadApplicationReleases.Add(new WorkloadApplicationRelease(TypeId, Version, "{}", clock.UtcNow));
        await db.SaveChangesAsync();

        await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        (await db.WorkloadApplicationReleases.AsNoTracking().SingleAsync()).DeploymentJson.Should().Be("{}");
    }

    [Fact]
    public async Task Stopping_an_application_records_it_and_holds_its_workloads()
    {
        await using var db = TestDbContextFactory.Create(nameof(Stopping_an_application_records_it_and_holds_its_workloads));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        var stopped = await Service(db).SetEnabledAsync(ActorId, deployed.Id, enabled: false, CancellationToken.None);

        stopped.Enabled.Should().BeFalse();
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).IsEnabled.Should().BeFalse();
        await enforcer.Received(1).EnforceAsync(deployed.Id, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, WorkloadRetention.RetainAll)]
    [InlineData(true, WorkloadRetention.PurgeAll)]
    public async Task Removing_an_application_tears_its_workloads_down_keeping_the_data_unless_asked(
        bool purgeData, WorkloadRetention retention)
    {
        await using var db = TestDbContextFactory.Create($"{nameof(Removing_an_application_tears_its_workloads_down_keeping_the_data_unless_asked)}_{purgeData}");
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        await Service(db).RemoveAsync(ActorId, deployed.Id, purgeData, CancellationToken.None);

        await lifecycle.Received(1).BeginUninstallAsync(deployed.Id, retention, Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Removing_the_media_plane_with_its_data_forgets_the_credentials_reeve_generated_for_it(
        bool purgeData, bool credentialsKept)
    {
        await using var db = TestDbContextFactory.Create(
            $"{nameof(Removing_the_media_plane_with_its_data_forgets_the_credentials_reeve_generated_for_it)}_{purgeData}");
        var plane = new Reeve.Domain.Applications.WorkloadApplication(
            Guid.NewGuid(), MediaPlaneApplication.TypeId, "Media plane",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
            ActorId, DateTimeOffset.UnixEpoch);
        db.WorkloadApplications.Add(plane);
        db.IntegrationSettings.Add(new Reeve.Domain.Entities.IntegrationSetting(
            Guid.NewGuid(), MediaPlaneCredentials.IntegrationKey, MediaPlaneCredentials.SettingKey, "{}", DateTimeOffset.UnixEpoch));
        db.IntegrationSettings.Add(new Reeve.Domain.Entities.IntegrationSetting(
            Guid.NewGuid(), MediaPlaneCredentials.IntegrationKey, "switches", "{}", DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();

        await Service(db).RemoveAsync(ActorId, plane.Id, purgeData, CancellationToken.None);

        (await db.IntegrationSettings.AnyAsync(setting => setting.SettingKey == MediaPlaneCredentials.SettingKey))
            .Should().Be(credentialsKept);
        (await db.IntegrationSettings.AnyAsync(setting => setting.SettingKey == "switches")).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_the_media_plane_keeps_the_application_when_its_credentials_cannot_be_forgotten()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_the_media_plane_keeps_the_application_when_its_credentials_cannot_be_forgotten));
        var plane = new Reeve.Domain.Applications.WorkloadApplication(
            Guid.NewGuid(), MediaPlaneApplication.TypeId, "Media plane",
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
            ActorId, DateTimeOffset.UnixEpoch);
        db.WorkloadApplications.Add(plane);
        db.IntegrationSettings.Add(new Reeve.Domain.Entities.IntegrationSetting(
            Guid.NewGuid(), MediaPlaneCredentials.IntegrationKey, MediaPlaneCredentials.SettingKey, "{}", DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        await RefusingTrigger.RefuseAsync(db, "DELETE", "integration.integration_settings");

        await RefusingTrigger.ShouldBeRefusedAsync(() => Service(db).RemoveAsync(ActorId, plane.Id, purgeData: true, CancellationToken.None));

        db.ChangeTracker.Clear();
        (await db.WorkloadApplications.AnyAsync(application => application.Id == plane.Id)).Should().BeTrue();
        (await db.IntegrationSettings.AnyAsync(setting => setting.SettingKey == MediaPlaneCredentials.SettingKey)).Should().BeTrue();
    }

    [Fact]
    public async Task A_plugin_pool_is_refused_by_the_generic_deploy_and_writes_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_plugin_pool_is_refused_by_the_generic_deploy_and_writes_nothing));

        var deploy = () => Service(db).DeployAsync(ActorId, PluginPoolApplication.TypeId, Request(Fingerprint), CancellationToken.None);

        var refused = (await deploy.Should().ThrowAsync<ApplicationRefusedException>()).Which;
        refused.Code.Should().Be(ApplicationRefusedException.Invalid);
        refused.Message.Should().Be(WorkloadApplicationService.PoolDeployedByPoolsText);
        await lifecycle.DidNotReceiveWithAnyArgs().MaterializeAsync(default!, default);
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_plugin_pool_is_deployed_under_the_application_id_its_pool_row_holds()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_plugin_pool_is_deployed_under_the_application_id_its_pool_row_holds));
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        var applicationId = await PoolRowAsync(db);

        var deployed = await Service(db).DeployPluginPoolAsync(
            ActorId, applicationId, new ApplicationDeployRequest { DisplayName = "Garage", RequirementsFingerprint = Fingerprint }, _ => Task.CompletedTask, CancellationToken.None);

        deployed.Id.Should().Be(applicationId);
        await lifecycle.Received(1).MaterializeAsync(
            Arg.Is<WorkloadGroupInstall>(install => install.GroupInstanceId == applicationId && install.GroupId == PluginPoolApplication.TypeId),
            Arg.Any<CancellationToken>());
        var stored = await db.WorkloadApplications.AsNoTracking().SingleAsync();
        stored.Id.Should().Be(applicationId);
        stored.TypeId.Should().Be(PluginPoolApplication.TypeId);
        stored.DisplayName.Should().Be("Garage");
    }

    [Fact]
    public async Task A_plugin_pool_deploy_is_refused_while_the_workloads_of_the_last_removed_pool_are_torn_down()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_plugin_pool_deploy_is_refused_while_the_workloads_of_the_last_removed_pool_are_torn_down));
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        TearingDownAPool();

        var poolApplicationId = await PoolRowAsync(db);
        var deploy = () => Service(db).DeployPluginPoolAsync(ActorId, poolApplicationId, Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        (await deploy.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Busy);
        await lifecycle.DidNotReceive().MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_plugin_pool_deploys_beside_a_running_pool_while_a_removed_pool_is_torn_down()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_plugin_pool_deploys_beside_a_running_pool_while_a_removed_pool_is_torn_down));
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        await SeedPoolAsync(db, "garage", Version);
        TearingDownAPool();

        await Service(db).DeployPluginPoolAsync(ActorId, await PoolRowAsync(db), Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        await lifecycle.Received(1).MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
    }

    private void TearingDownAPool()
    {
        var leftover = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), PluginPoolApplication.TypeId, PluginPoolApplication.TypeId, clock.UtcNow);
        leftover.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, "removed", clock.UtcNow);
        IReadOnlyList<WorkloadInstance> terminating = [leftover];
        workloadInstances.ListByStateAsync(WorkloadInstanceState.Terminating, Arg.Any<CancellationToken>()).Returns(terminating);
    }

    [Fact]
    public async Task Two_plugin_pools_are_deployed_side_by_side()
    {
        await using var db = TestDbContextFactory.Create(nameof(Two_plugin_pools_are_deployed_side_by_side));
        RequireTheTypeOf(PluginPoolApplication.TypeId);

        await Service(db).DeployPluginPoolAsync(ActorId, await PoolRowAsync(db), Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);
        await Service(db).DeployPluginPoolAsync(ActorId, await PoolRowAsync(db), Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        (await db.WorkloadApplications.CountAsync(application => application.TypeId == PluginPoolApplication.TypeId)).Should().Be(2);
    }

    [Fact]
    public async Task A_plugin_pool_is_refused_by_the_generic_remove_and_kept()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_plugin_pool_is_refused_by_the_generic_remove_and_kept));
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        var applicationId = Guid.NewGuid();
        await PoolRowAsync(db, applicationId);
        await Service(db).DeployPluginPoolAsync(ActorId, applicationId, Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        var remove = () => Service(db).RemoveAsync(ActorId, applicationId, purgeData: true, CancellationToken.None);

        var refused = (await remove.Should().ThrowAsync<ApplicationRefusedException>()).Which;
        refused.Code.Should().Be(ApplicationRefusedException.Invalid);
        refused.Message.Should().Be(WorkloadApplicationService.PoolDeployedByPoolsText);
        await lifecycle.DidNotReceiveWithAnyArgs().BeginUninstallAsync(default, default, default);
        (await db.WorkloadApplications.AnyAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task Removing_a_plugin_pool_tears_its_workloads_down_with_their_data_and_removes_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_a_plugin_pool_tears_its_workloads_down_with_their_data_and_removes_it));
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        var applicationId = Guid.NewGuid();
        await PoolRowAsync(db, applicationId);
        await Service(db).DeployPluginPoolAsync(ActorId, applicationId, Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        var removed = await Service(db).RemovePluginPoolAsync(ActorId, applicationId, _ => Task.CompletedTask, CancellationToken.None);

        removed.Should().BeTrue();
        await lifecycle.Received(1).BeginUninstallAsync(applicationId, WorkloadRetention.PurgeAll, Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Removing_a_plugin_pool_whose_application_is_gone_answers_false_tears_nothing_down_and_still_removes_the_pool()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_a_plugin_pool_whose_application_is_gone_answers_false_tears_nothing_down_and_still_removes_the_pool));
        var poolRemoved = false;

        var removed = await Service(db).RemovePluginPoolAsync(
            ActorId, Guid.NewGuid(), _ => { poolRemoved = true; return Task.CompletedTask; }, CancellationToken.None);

        removed.Should().BeFalse();
        poolRemoved.Should().BeTrue();
        await lifecycle.DidNotReceiveWithAnyArgs().BeginUninstallAsync(default, default, default);
    }

    [Fact]
    public async Task Removing_a_plugin_pool_runs_the_step_before_the_teardown_and_never_when_the_change_is_refused()
    {
        await using var db = TestDbContextFactory.Create(nameof(Removing_a_plugin_pool_runs_the_step_before_the_teardown_and_never_when_the_change_is_refused));
        RequireTheTypeOf(PluginPoolApplication.TypeId);
        var applicationId = Guid.NewGuid();
        await PoolRowAsync(db, applicationId);
        await Service(db).DeployPluginPoolAsync(ActorId, applicationId, Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);
        var steps = new List<string>();
        lifecycle.BeginUninstallAsync(applicationId, Arg.Any<WorkloadRetention>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                steps.Add("teardown");
                return Task.CompletedTask;
            });
        activeIntents.GetActiveIntentIdAsync(applicationId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var refused = () => Service(db).RemovePluginPoolAsync(
            ActorId, applicationId, _ => Task.CompletedTask, CancellationToken.None, _ => { steps.Add("step"); return Task.CompletedTask; });
        (await refused.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        steps.Should().BeEmpty();

        activeIntents.GetActiveIntentIdAsync(applicationId, Arg.Any<CancellationToken>()).Returns((Guid?)null);
        await Service(db).RemovePluginPoolAsync(
            ActorId, applicationId, _ => Task.CompletedTask, CancellationToken.None, _ => { steps.Add("step"); return Task.CompletedTask; });

        steps.Should().Equal("step", "teardown");
    }

    private static async Task<Guid> PoolRowAsync(ReeveDbContext db, Guid? applicationId = null)
    {
        var id = applicationId ?? Guid.NewGuid();
        db.PluginPools.Add(PluginPool.ForApplication($"pool-{id:N}"[..13], "Pool", $"hash-{id:N}", $"protected-{id:N}", id, DateTimeOffset.UnixEpoch));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return id;
    }

    [Fact]
    public async Task A_second_matter_bridge_is_refused_while_one_is_deployed()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_second_matter_bridge_is_refused_while_one_is_deployed));
        await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        var second = () => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        (await second.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
        await lifecycle.Received(1).MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_singleton_deploy_is_refused_while_the_workloads_of_a_removed_one_are_torn_down()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_singleton_deploy_is_refused_while_the_workloads_of_a_removed_one_are_torn_down));
        var leftover = Row(Guid.NewGuid(), Guid.NewGuid());
        leftover.TransitionTo(WorkloadInstanceState.Terminating, WorkloadStateReason.Uninstalling, "removed", clock.UtcNow);
        IReadOnlyList<WorkloadInstance> terminating = [leftover];
        workloadInstances.ListByStateAsync(WorkloadInstanceState.Terminating, Arg.Any<CancellationToken>()).Returns(terminating);

        var deploy = () => Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        (await deploy.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Busy);
        await lifecycle.DidNotReceive().MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Listing_applications_reads_the_manifest_of_the_version_each_group_runs()
    {
        await using var db = TestDbContextFactory.Create(nameof(Listing_applications_reads_the_manifest_of_the_version_each_group_runs));
        await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);
        var group = WorkloadGroup.Record(TypeId, ApplicationManifestSource.SourceKey, Version, clock.UtcNow);
        groups.GetAsync(TypeId, Arg.Any<CancellationToken>()).Returns(group);

        var listed = await Service(db).ListAsync(CancellationToken.None);

        listed.Should().ContainSingle().Which.DeploymentJson.Should().Be(catalog.Find(TypeId)!.DeploymentJson);
    }

    [Fact]
    public async Task A_deployed_application_reads_the_manifest_of_the_version_its_group_runs()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_deployed_application_reads_the_manifest_of_the_version_its_group_runs));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);
        var group = WorkloadGroup.Record(TypeId, ApplicationManifestSource.SourceKey, Version, clock.UtcNow);
        groups.GetAsync(TypeId, Arg.Any<CancellationToken>()).Returns(group);

        var read = await Service(db).GetAsync(deployed.Id, CancellationToken.None);

        read.Version.Should().Be(Version);
        read.DeploymentJson.Should().Be(catalog.Find(TypeId)!.DeploymentJson);
    }

    [Fact]
    public async Task An_unknown_application_type_is_not_found()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_unknown_application_type_is_not_found));

        var deploy = () => Service(db).DeployAsync(ActorId, "no-such-application", Request(Fingerprint), CancellationToken.None);

        await deploy.Should().ThrowAsync<ApplicationNotFoundException>();
    }

    private const string RunningVersion = "9.9.8";

    [Fact]
    public async Task An_application_whose_group_runs_another_version_offers_the_one_this_build_has()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_application_whose_group_runs_another_version_offers_the_one_this_build_has));
        var application = await SeedRunningAsync(db, RunningVersion);

        var behind = await Service(db).GetAsync(application.Id, CancellationToken.None);
        RunsVersion(Version);
        var current = await Service(db).GetAsync(application.Id, CancellationToken.None);

        behind.Version.Should().Be(RunningVersion);
        behind.AvailableVersion.Should().Be(Version);
        current.AvailableVersion.Should().BeNull();
    }

    [Fact]
    public async Task An_application_names_the_update_it_is_running()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_application_names_the_update_it_is_running));
        var application = await SeedRunningAsync(db, RunningVersion);
        var intentId = Guid.NewGuid();
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(intentId);

        var read = await Service(db).GetAsync(application.Id, CancellationToken.None);

        read.UpdateIntentId.Should().Be(intentId);
    }

    [Fact]
    public async Task An_update_preview_renders_the_consent_of_the_builds_manifest_with_the_values_the_application_keeps()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_preview_renders_the_consent_of_the_builds_manifest_with_the_values_the_application_keeps));
        var application = await SeedRunningAsync(db, RunningVersion, new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["deviceName"] = "Office bridge",
            ["logLevel"] = "info",
        });
        preview.GetDeploymentConsentPreviewAsync(
                Arg.Any<DeploymentManifest>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadConsentPreviewResponse { Ok = true });

        var previewed = await Service(db).PreviewUpdateAsync(
            application.Id,
            new ApplicationUpdatePreviewRequest { Parameters = new Dictionary<string, string?> { ["logLevel"] = "debug" } },
            CancellationToken.None);

        previewed.FromVersion.Should().Be(RunningVersion);
        previewed.ToVersion.Should().Be(Version);
        previewed.RequirementsFingerprint.Should().Be(Fingerprint);
        previewed.RequiresPrivilegedInstall.Should().BeFalse();
        await preview.Received(1).GetDeploymentConsentPreviewAsync(
            catalog.Find(TypeId)!.Deployment, TypeId, Version,
            Arg.Is<IReadOnlyDictionary<string, string?>?>(values =>
                values!["deviceName"] == "Office bridge" && values["logLevel"] == "debug"),
            DockerProvider.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_and_its_preview_refuse_a_value_the_type_does_not_accept_before_anything_starts()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_and_its_preview_refuse_a_value_the_type_does_not_accept_before_anything_starts));
        var application = await SeedRunningAsync(db, RunningVersion);
        var values = new Dictionary<string, string?> { ["workload.replicas"] = "2" };

        var previewing = () => Service(db).PreviewUpdateAsync(
            application.Id, new ApplicationUpdatePreviewRequest { Parameters = values }, CancellationToken.None);
        var updating = () => Service(db).UpdateAsync(
            ActorId, application.Id, new ApplicationUpdateRequest { RequirementsFingerprint = Fingerprint, Parameters = values },
            CancellationToken.None);

        (await previewing.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
        (await updating.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_starts_a_workload_update_to_the_builds_version_and_records_its_manifest()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_starts_a_workload_update_to_the_builds_version_and_records_its_manifest));
        var application = await SeedRunningAsync(db, RunningVersion);
        var intentId = Guid.NewGuid();
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateInitiationResult.Started(intentId));
        var values = new Dictionary<string, string?> { ["healthPort"] = "8091" };

        await Service(db).UpdateAsync(
            ActorId, application.Id, new ApplicationUpdateRequest { RequirementsFingerprint = Fingerprint, Parameters = values },
            CancellationToken.None);

        await updates.Received(1).InitiateAsync(
            Arg.Is<WorkloadUpdateInitiationRequest>(request => request.PluginInstanceId == application.Id
                && request.CandidateVersion == Version
                && request.Precondition.RequirementsFingerprint == Fingerprint
                && request.ActorUserId == ActorId
                && request.OperatorParameters!["healthPort"] == "8091"),
            Arg.Any<CancellationToken>());
        await requirements.Received().ForUpdateAsync(
            application.Id, Version,
            Arg.Is<IReadOnlyDictionary<string, string?>?>(submitted => submitted!["healthPort"] == "8091"),
            Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplicationReleases.AsNoTracking().Select(release => release.Version).ToListAsync())
            .Should().Contain(Version);
    }

    [Fact]
    public async Task An_update_records_the_consent_to_what_the_recorded_one_does_not_cover()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_records_the_consent_to_what_the_recorded_one_does_not_cover));
        var application = await SeedRunningAsync(db, RunningVersion, consent: new ConsentedDeploymentProfile(
            new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)));
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateInitiationResult.Started(Guid.NewGuid()));

        await Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        var stored = await db.WorkloadApplications.AsNoTracking().SingleAsync();
        stored.ConsentedProfile.Workloads.Should().ContainKey("matter-bridge");
        stored.ConsentedProfile.Workloads["matter-bridge"].Covers(RequiredByTheBuild()["matter-bridge"], out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_joins_what_the_new_version_requires_with_what_the_running_one_was_allowed()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_joins_what_the_new_version_requires_with_what_the_running_one_was_allowed));
        var running = RequiredByTheBuild()["matter-bridge"] with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/old" } };
        var next = RequiredByTheBuild()["matter-bridge"] with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/new" } };
        var application = await SeedRunningAsync(db, RunningVersion, consent: Consent(running));
        Requires(application.Id, next);
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateInitiationResult.Started(Guid.NewGuid()));

        await Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        var recorded = (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"];
        recorded.Covers(next, out _).Should().BeTrue();
        recorded.Covers(running, out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_whose_requirements_conflict_with_the_recorded_consent_is_refused_and_changes_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_whose_requirements_conflict_with_the_recorded_consent_is_refused_and_changes_nothing));
        var running = RequiredByTheBuild()["matter-bridge"] with { FsGroup = 1000 };
        var next = RequiredByTheBuild()["matter-bridge"] with
        {
            FsGroup = 2000,
            DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/new" },
        };
        var application = await SeedRunningAsync(db, RunningVersion, consent: Consent(running));
        Requires(application.Id, next);

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"].FsGroup
            .Should().Be(1000);
    }

    [Fact]
    public async Task An_application_whose_manifest_this_build_ships_unchanged_has_nothing_to_update()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_application_whose_manifest_this_build_ships_unchanged_has_nothing_to_update));
        var application = await SeedRunningAsync(db, RunningVersion, manifest: catalog.Find(TypeId)!.DeploymentJson);

        var read = await Service(db).GetAsync(application.Id, CancellationToken.None);
        var listed = (await Service(db).ListAsync(CancellationToken.None)).Single();
        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        read.Version.Should().Be(Version);
        listed.Version.Should().Be(Version);
        read.AvailableVersion.Should().BeNull();
        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
    }

    [Fact]
    public async Task An_application_is_neither_stopped_nor_removed_while_it_is_being_updated()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_application_is_neither_stopped_nor_removed_while_it_is_being_updated));
        var application = await SeedRunningAsync(db, RunningVersion);
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var stop = () => Service(db).SetEnabledAsync(ActorId, application.Id, false, CancellationToken.None);
        var remove = () => Service(db).RemoveAsync(ActorId, application.Id, purgeData: false, CancellationToken.None);

        (await stop.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await remove.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).IsEnabled.Should().BeTrue();
        await lifecycle.DidNotReceive().BeginUninstallAsync(Arg.Any<Guid>(), Arg.Any<WorkloadRetention>(), Arg.Any<CancellationToken>());
        await enforcer.DidNotReceive().EnforceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_into_a_privilege_the_recorded_consent_does_not_cover_is_refused_while_privileged_installs_are_switched_off()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_into_a_privilege_the_recorded_consent_does_not_cover_is_refused_while_privileged_installs_are_switched_off));
        var application = await SeedRunningAsync(db, RunningVersion, consent: new ConsentedDeploymentProfile(
            new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)));
        capabilities.IsOn(CapabilitySwitches.PrivilegedInstall).Returns(false);

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        await update.Should().ThrowAsync<CapabilitySwitchedOffException>();
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_of_a_privilege_the_recorded_consent_covers_runs_while_privileged_installs_are_switched_off()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_of_a_privilege_the_recorded_consent_covers_runs_while_privileged_installs_are_switched_off));
        var application = await SeedRunningAsync(db, RunningVersion);
        capabilities.IsOn(CapabilitySwitches.PrivilegedInstall).Returns(false);
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateInitiationResult.Started(Guid.NewGuid()));

        await Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        await updates.Received(1).InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_reviewed_under_other_requirements_is_refused_and_starts_nothing()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_reviewed_under_other_requirements_is_refused_and_starts_nothing));
        var application = await SeedRunningAsync(db, RunningVersion);

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest("an-older-review"), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.RequirementsChanged);
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_stopped_application_is_not_updated()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_stopped_application_is_not_updated));
        var application = await SeedRunningAsync(db, RunningVersion, enabled: false);

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Message.Should().Contain("Start it, then update it");
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_application_at_the_builds_version_has_nothing_to_update_to()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_application_at_the_builds_version_has_nothing_to_update_to));
        var application = await SeedRunningAsync(db, Version);

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Invalid);
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_update_asked_for_while_one_runs_is_refused_as_busy_and_records_no_consent()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_asked_for_while_one_runs_is_refused_as_busy_and_records_no_consent));
        var (application, _, next) = await RunningWithANewDeviceAsync(db);
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Busy);
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"]
            .Covers(next, out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_another_replica_started_first_keeps_the_consent_it_needs()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_another_replica_started_first_keeps_the_consent_it_needs));
        var (application, _, next) = await RunningWithANewDeviceAsync(db);
        Guid? active = null;
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(_ => active);
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                active = Guid.NewGuid();
                return WorkloadUpdateInitiationResult.AlreadyInProgress(active.Value);
            });

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"]
            .Covers(next, out _).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_the_library_refuses_is_refused_with_its_reason()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_the_library_refuses_is_refused_with_its_reason));
        var application = await SeedRunningAsync(db, RunningVersion);
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadUpdateInitiationResult.Refused("the library says no"));

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>())
            .Which.Message.Should().Be("the library says no");
    }

    [Fact]
    public async Task An_update_whose_start_fails_before_any_update_exists_puts_the_recorded_consent_back()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_whose_start_fails_before_any_update_exists_puts_the_recorded_consent_back));
        var (application, running, next) = await RunningWithANewDeviceAsync(db);
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<WorkloadUpdateInitiationResult>(new InvalidOperationException("the database went away")));

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        await update.Should().ThrowAsync<InvalidOperationException>();
        var stored = (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"];
        stored.Covers(running, out _).Should().BeTrue();
        stored.Covers(next, out _).Should().BeFalse();
    }

    [Fact]
    public async Task An_update_whose_start_fails_after_the_update_exists_keeps_the_joined_consent()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_whose_start_fails_after_the_update_exists_keeps_the_joined_consent));
        var (application, _, next) = await RunningWithANewDeviceAsync(db);
        Guid? active = null;
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(_ => active);
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                active = Guid.NewGuid();
                return Task.FromException<WorkloadUpdateInitiationResult>(new OperationCanceledException());
            });

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        await update.Should().ThrowAsync<OperationCanceledException>();
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"]
            .Covers(next, out _).Should().BeTrue();
    }

    [Fact]
    public async Task A_refused_update_leaves_a_consent_another_change_recorded_meanwhile()
    {
        var name = nameof(A_refused_update_leaves_a_consent_another_change_recorded_meanwhile);
        await using var db = TestDbContextFactory.Create(name);
        var (application, running, _) = await RunningWithANewDeviceAsync(db);
        var other = running with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/other" } };
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var writer = TestDbContextFactory.Create(name, ensureFresh: false, ensureCreated: false);
                var row = await writer.WorkloadApplications.SingleAsync();
                row.RecordConsent(Consent(other), clock.UtcNow);
                await writer.SaveChangesAsync();
                return WorkloadUpdateInitiationResult.Refused("the library says no");
            });

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        await update.Should().ThrowAsync<ApplicationRefusedException>();
        db.ChangeTracker.Clear();
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads["matter-bridge"].DevicePaths
            .Should().BeEquivalentTo(["/dev/other"]);
    }

    [Fact]
    public async Task An_update_whose_start_fails_reports_that_failure_even_when_settling_its_consent_fails_too()
    {
        await using var db = TestDbContextFactory.Create(nameof(An_update_whose_start_fails_reports_that_failure_even_when_settling_its_consent_fails_too));
        var (application, _, _) = await RunningWithANewDeviceAsync(db);
        var failed = false;
        updates.InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                failed = true;
                return Task.FromException<WorkloadUpdateInitiationResult>(new TimeoutException("the library timed out"));
            });
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>())
            .Returns(_ => failed
                ? Task.FromException<Guid?>(new InvalidOperationException("the intents could not be read"))
                : Task.FromResult<Guid?>(null));

        var update = () => Service(db).UpdateAsync(ActorId, application.Id, UpdateRequest(Fingerprint), CancellationToken.None);

        (await update.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Be("the library timed out");
    }

    private const string PoolWorkloadId = "plugin-pool";

    [Fact]
    public async Task The_pools_update_preview_lists_every_pool_and_starts_on_its_own_when_nothing_widens()
    {
        await using var db = TestDbContextFactory.Create(nameof(The_pools_update_preview_lists_every_pool_and_starts_on_its_own_when_nothing_widens));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        var attic = await SeedPoolAsync(db, "attic", RunningVersion);
        ConsentPreviews(ok: true);

        var previewed = await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None);

        previewed.Should().NotBeNull();
        previewed!.FromVersion.Should().Be(RunningVersion);
        previewed.ToVersion.Should().Be(Version);
        previewed.Automatic.Should().BeTrue();
        previewed.Pools.Select(pool => (pool.ApplicationId, pool.PoolId, pool.RequirementsFingerprint))
            .Should().BeEquivalentTo([(garage.Id, "garage", Fingerprint), (attic.Id, "attic", Fingerprint)]);
        previewed.Pools.Should().OnlyContain(pool => !pool.WidensConsent && !pool.RequiresPrivilegedInstall && pool.Enabled);
    }

    [Fact]
    public async Task Pools_that_run_the_manifest_this_build_ships_have_nothing_to_update()
    {
        await using var db = TestDbContextFactory.Create(nameof(Pools_that_run_the_manifest_this_build_ships_have_nothing_to_update));
        await SeedPoolAsync(db, "garage", RunningVersion, manifest: catalog.Find(PluginPoolApplication.TypeId)!.DeploymentJson);

        (await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_pools_update_that_needs_more_than_a_pool_was_allowed_waits_for_a_review()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pools_update_that_needs_more_than_a_pool_was_allowed_waits_for_a_review));
        await SeedPoolAsync(db, "garage", RunningVersion);
        await SeedPoolAsync(db, "attic", RunningVersion, consent: new ConsentedDeploymentProfile(
            new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)));
        ConsentPreviews(ok: true);

        var previewed = await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None);

        previewed!.Automatic.Should().BeFalse();
        previewed.Pools.Single(pool => pool.PoolId == "attic").WidensConsent.Should().BeTrue();
        previewed.Pools.Single(pool => pool.PoolId == "garage").WidensConsent.Should().BeFalse();
    }

    [Fact]
    public async Task A_pools_update_to_this_version_that_did_not_complete_is_not_started_again_on_its_own()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pools_update_to_this_version_that_did_not_complete_is_not_started_again_on_its_own));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        await SeedPoolAsync(db, "attic", RunningVersion);
        ConsentPreviews(ok: true);
        FailedUpdateOf(garage.Id, Version);

        var previewed = await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None);

        previewed!.Automatic.Should().BeFalse();
        previewed.Pools.Single(pool => pool.PoolId == "garage").LastUpdateFailed.Should().BeTrue();
        previewed.Pools.Single(pool => pool.PoolId == "attic").LastUpdateFailed.Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_update_to_another_version_leaves_the_pools_update_automatic()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_failed_update_to_another_version_leaves_the_pools_update_automatic));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        ConsentPreviews(ok: true);
        FailedUpdateOf(garage.Id, "0.0.1");

        (await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None))!.Automatic.Should().BeTrue();
    }

    private void FailedUpdateOf(Guid applicationId, string toVersion)
    {
        var intent = WorkloadUpdateIntent.Create(Guid.NewGuid(), applicationId, RunningVersion, toVersion, clock.UtcNow);
        intent.Fail("health gate", clock.UtcNow);
        intent.MarkRollbackFailed("health gate", clock.UtcNow);
        intents.GetLatestForInstanceAsync(applicationId, Arg.Any<CancellationToken>()).Returns(intent);
    }

    [Fact]
    public async Task A_stopped_pool_keeps_the_pools_update_from_starting_on_its_own()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_stopped_pool_keeps_the_pools_update_from_starting_on_its_own));
        await SeedPoolAsync(db, "garage", RunningVersion, enabled: false);
        ConsentPreviews(ok: true);

        (await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None))!.Automatic.Should().BeFalse();
    }

    [Fact]
    public async Task Updating_the_pools_starts_one_cohort_over_every_pool_and_records_the_builds_manifest()
    {
        await using var db = TestDbContextFactory.Create(nameof(Updating_the_pools_starts_one_cohort_over_every_pool_and_records_the_builds_manifest));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        var attic = await SeedPoolAsync(db, "attic", RunningVersion);
        var cohortId = Guid.NewGuid();
        Cohorts.InitiateCohortAsync(Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateCohortInitiationResult
            {
                Outcome = WorkloadUpdateInitiationOutcome.Started,
                CohortId = cohortId,
                Members = [new(garage.Id, Guid.NewGuid(), 0), new(attic.Id, Guid.NewGuid(), 1)],
            });

        var started = await Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage, attic), CancellationToken.None);

        started.Should().Be(cohortId);
        await Cohorts.Received(1).InitiateCohortAsync(
            Arg.Is<WorkloadUpdateCohortInitiationRequest>(request => request.CandidateVersion == Version
                && request.ActorUserId == ActorId
                && request.Members.Select(member => member.GroupInstanceId).ToHashSet().SetEquals(new[] { garage.Id, attic.Id })
                && request.Members.All(member => member.Precondition.RequirementsFingerprint == Fingerprint)),
            Arg.Any<CancellationToken>());
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
        (await db.WorkloadApplicationReleases.AsNoTracking()
                .Where(release => release.TypeId == PluginPoolApplication.TypeId)
                .Select(release => release.Version).ToListAsync())
            .Should().Contain(Version);
    }

    [Fact]
    public async Task Updating_the_pools_is_refused_when_a_pool_was_deployed_since_the_review()
    {
        await using var db = TestDbContextFactory.Create(nameof(Updating_the_pools_is_refused_when_a_pool_was_deployed_since_the_review));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        await SeedPoolAsync(db, "attic", RunningVersion);

        var update = () => Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.RequirementsChanged);
        await Cohorts.DidNotReceiveWithAnyArgs().InitiateCohortAsync(default!, default);
    }

    [Fact]
    public async Task Updating_the_pools_is_refused_while_a_pool_is_stopped_and_names_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(Updating_the_pools_is_refused_while_a_pool_is_stopped_and_names_it));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        var attic = await SeedPoolAsync(db, "attic", RunningVersion, enabled: false);

        var update = () => Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage, attic), CancellationToken.None);

        var refused = (await update.Should().ThrowAsync<ApplicationRefusedException>()).Which;
        refused.Code.Should().Be(ApplicationRefusedException.Invalid);
        refused.Message.Should().Contain("'attic'");
        await Cohorts.DidNotReceiveWithAnyArgs().InitiateCohortAsync(default!, default);
    }

    [Fact]
    public async Task Updating_the_pools_reviewed_under_other_requirements_is_refused_and_records_no_consent()
    {
        await using var db = TestDbContextFactory.Create(nameof(Updating_the_pools_reviewed_under_other_requirements_is_refused_and_records_no_consent));
        var narrow = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion, consent: narrow);

        var update = () => Service(db).UpdatePluginPoolsAsync(
            ActorId, new Dictionary<Guid, string> { [garage.Id] = "another-fingerprint" }, CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.RequirementsChanged);
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads.Should().BeEmpty();
        await Cohorts.DidNotReceiveWithAnyArgs().InitiateCohortAsync(default!, default);
    }

    [Fact]
    public async Task A_pools_cohort_the_library_refuses_puts_each_pools_consent_back()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pools_cohort_the_library_refuses_puts_each_pools_consent_back));
        var narrow = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion, consent: narrow);
        var attic = await SeedPoolAsync(db, "attic", RunningVersion, consent: narrow);
        Cohorts.InitiateCohortAsync(Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateCohortInitiationResult
            {
                Outcome = WorkloadUpdateInitiationOutcome.Refused,
                RefusalMessage = "Cohort coverage for group 'plugin-pool' is incomplete.",
            });

        var update = () => Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage, attic), CancellationToken.None);

        var refused = (await update.Should().ThrowAsync<ApplicationRefusedException>()).Which;
        refused.Message.Should().Contain("incomplete");
        (await db.WorkloadApplications.AsNoTracking().ToListAsync())
            .Should().OnlyContain(application => application.ConsentedProfile.Workloads.Count == 0);
    }

    [Fact]
    public async Task A_pools_cohort_another_replica_started_first_keeps_the_consent_it_needs()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pools_cohort_another_replica_started_first_keeps_the_consent_it_needs));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion, consent: new ConsentedDeploymentProfile(
            new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)));
        Guid? active = null;
        activeIntents.GetActiveIntentIdAsync(garage.Id, Arg.Any<CancellationToken>()).Returns(_ => active);
        Cohorts.InitiateCohortAsync(Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                active = Guid.NewGuid();
                return new WorkloadUpdateCohortInitiationResult { Outcome = WorkloadUpdateInitiationOutcome.AlreadyInProgress };
            });

        var update = () => Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile.Workloads.Should().ContainKey(PoolWorkloadId);
    }

    [Fact]
    public async Task A_pool_whose_workloads_were_never_created_does_not_hold_up_the_update_of_the_others()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_whose_workloads_were_never_created_does_not_hold_up_the_update_of_the_others));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        var attic = await SeedPoolAsync(db, "attic", RunningVersion);
        workloadInstances.ListByPluginInstanceAsync(attic.Id, Arg.Any<CancellationToken>()).Returns([]);
        ConsentPreviews(ok: true);

        var previewed = await Service(db).PreviewPluginPoolsUpdateAsync(CancellationToken.None);

        previewed!.Automatic.Should().BeTrue();
        previewed.Pools.Should().ContainSingle().Which.ApplicationId.Should().Be(garage.Id);
    }

    [Fact]
    public async Task A_pool_is_not_updated_or_previewed_alone()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_is_not_updated_or_previewed_alone));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);

        var update = () => Service(db).UpdateAsync(ActorId, garage.Id, UpdateRequest(Fingerprint), CancellationToken.None);
        var previewing = () => Service(db).PreviewUpdateAsync(garage.Id, new ApplicationUpdatePreviewRequest(), CancellationToken.None);

        (await update.Should().ThrowAsync<ApplicationRefusedException>()).Which.Message.Should().Be(WorkloadApplicationService.PoolsUpdatedTogetherText);
        (await previewing.Should().ThrowAsync<ApplicationRefusedException>()).Which.Message.Should().Be(WorkloadApplicationService.PoolsUpdatedTogetherText);
        await updates.DidNotReceive().InitiateAsync(Arg.Any<WorkloadUpdateInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pool_is_not_deployed_while_the_deployed_pools_run_an_older_manifest()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_is_not_deployed_while_the_deployed_pools_run_an_older_manifest));
        await SeedPoolAsync(db, "garage", RunningVersion);
        RequireTheTypeOf(PluginPoolApplication.TypeId);

        var poolApplicationId = await PoolRowAsync(db);
        var deploy = () => Service(db).DeployPluginPoolAsync(ActorId, poolApplicationId, Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        (await deploy.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Held);
        await lifecycle.DidNotReceiveWithAnyArgs().MaterializeAsync(default!, default);
        (await db.WorkloadApplications.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_pool_joins_the_deployed_pools_at_their_version_when_this_build_ships_their_manifest_unchanged()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_joins_the_deployed_pools_at_their_version_when_this_build_ships_their_manifest_unchanged));
        await SeedPoolAsync(db, "garage", RunningVersion, manifest: catalog.Find(PluginPoolApplication.TypeId)!.DeploymentJson);
        RequireTheTypeOf(PluginPoolApplication.TypeId);

        await Service(db).DeployPluginPoolAsync(ActorId, await PoolRowAsync(db), Request(Fingerprint), _ => Task.CompletedTask, CancellationToken.None);

        await lifecycle.Received(1).MaterializeAsync(
            Arg.Is<WorkloadGroupInstall>(install => install.GroupId == PluginPoolApplication.TypeId && install.Version == RunningVersion),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("deploy")]
    [InlineData("update")]
    [InlineData("stop")]
    [InlineData("start")]
    [InlineData("remove")]
    public async Task With_workload_operations_off_an_application_write_is_refused_and_changes_nothing(string write)
    {
        await using var db = TestDbContextFactory.Create($"{nameof(With_workload_operations_off_an_application_write_is_refused_and_changes_nothing)}_{write}");
        var enabled = write != "start";
        var application = write == "deploy" ? null : await SeedRunningAsync(db, RunningVersion, enabled: enabled);
        capabilities.IsOn(CapabilitySwitches.WorkloadOperations).Returns(false);
        var authorization = Substitute.For<IAuthorizationService>();
        var service = Service(db, authorization);
        Func<Task> act = write switch
        {
            "deploy" => () => service.DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None),
            "update" => () => service.UpdateAsync(ActorId, application!.Id, UpdateRequest(Fingerprint), CancellationToken.None),
            "stop" => () => service.SetEnabledAsync(ActorId, application!.Id, false, CancellationToken.None),
            "start" => () => service.SetEnabledAsync(ActorId, application!.Id, true, CancellationToken.None),
            "remove" => () => service.RemoveAsync(ActorId, application!.Id, purgeData: false, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, null),
        };

        (await act.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("workload-operations");

        await authorization.DidNotReceiveWithAnyArgs().EnsurePermissionAsync(default, default!, default);
        (await db.WorkloadApplications.AsNoTracking().Select(row => row.IsEnabled).ToListAsync())
            .Should().Equal(application is null ? [] : [enabled]);
        lifecycle.ReceivedCalls().Should().BeEmpty();
        updates.ReceivedCalls().Should().BeEmpty();
        enforcer.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(PluginPoolApplication.TypeId, "plugin-install")]
    [InlineData(MediaPlaneApplication.TypeId, "workload-operations")]
    public async Task Stopping_an_application_asks_the_switch_of_its_type_and_no_other(string typeId, string capability)
    {
        await using var db = TestDbContextFactory.Create($"{nameof(Stopping_an_application_asks_the_switch_of_its_type_and_no_other)}_{typeId}");
        var application = new WorkloadApplication(
            Guid.NewGuid(), typeId, typeId,
            new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)),
            ActorId, clock.UtcNow);
        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var (asked, other) = capability == "plugin-install"
            ? (CapabilitySwitches.PluginInstall, CapabilitySwitches.WorkloadOperations)
            : (CapabilitySwitches.WorkloadOperations, CapabilitySwitches.PluginInstall);
        capabilities.IsOn(asked).Returns(false);

        var refused = () => Service(db).SetEnabledAsync(ActorId, application.Id, false, CancellationToken.None);

        (await refused.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be(capability);
        (await db.WorkloadApplications.AsNoTracking().SingleAsync()).IsEnabled.Should().BeTrue();

        capabilities.IsOn(asked).Returns(true);
        capabilities.IsOn(other).Returns(false);

        (await Service(db).SetEnabledAsync(ActorId, application.Id, false, CancellationToken.None)).Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task With_plugin_install_off_a_user_cannot_update_the_pools_and_the_host_still_does()
    {
        await using var db = TestDbContextFactory.Create(nameof(With_plugin_install_off_a_user_cannot_update_the_pools_and_the_host_still_does));
        var garage = await SeedPoolAsync(db, "garage", RunningVersion);
        Cohorts.InitiateCohortAsync(Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateCohortInitiationResult
            {
                Outcome = WorkloadUpdateInitiationOutcome.Started,
                CohortId = Guid.NewGuid(),
                Members = [new(garage.Id, Guid.NewGuid(), 0)],
            });
        capabilities.IsOn(CapabilitySwitches.PluginInstall).Returns(false);

        var asUser = () => Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage), CancellationToken.None);

        (await asUser.Should().ThrowAsync<CapabilitySwitchedOffException>()).Which.Capability.Should().Be("plugin-install");
        await Cohorts.DidNotReceive().InitiateCohortAsync(Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>());

        await Service(db).UpdatePluginPoolsAsync(ActorId, Reviewed(garage), CancellationToken.None, CapabilityCaller.System);

        await Cohorts.Received(1).InitiateCohortAsync(Arg.Any<WorkloadUpdateCohortInitiationRequest>(), Arg.Any<CancellationToken>());
    }

    private IWorkloadUpdateCohortInitiator Cohorts => (IWorkloadUpdateCohortInitiator)updates;

    private static Dictionary<Guid, string> Reviewed(params WorkloadApplication[] pools)
        => pools.ToDictionary(pool => pool.Id, _ => Fingerprint);

    private void ConsentPreviews(bool ok)
        => preview.GetDeploymentConsentPreviewAsync(
                Arg.Any<DeploymentManifest>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<WorkloadProviderId?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadConsentPreviewResponse { Ok = ok });

    private IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> RequiredByThePool()
        => WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            catalog.Find(PluginPoolApplication.TypeId)!.Deployment, null, DockerProvider.Descriptor).Workloads;

    private async Task<WorkloadApplication> SeedPoolAsync(
        ReeveDbContext db,
        string poolId,
        string version,
        ConsentedDeploymentProfile? consent = null,
        bool enabled = true,
        string? manifest = null)
    {
        var application = new WorkloadApplication(
            Guid.NewGuid(), PluginPoolApplication.TypeId, poolId,
            consent ?? new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(RequiredByThePool(), StringComparer.Ordinal)),
            ActorId, clock.UtcNow);
        application.SetEnabled(enabled, clock.UtcNow);
        db.WorkloadApplications.Add(application);
        db.PluginPools.Add(PluginPool.ForApplication(poolId, poolId, $"hash-{poolId}", $"protected-{poolId}", application.Id, clock.UtcNow));
        if (!await db.WorkloadApplicationReleases.AnyAsync(release => release.TypeId == PluginPoolApplication.TypeId && release.Version == version))
        {
            db.WorkloadApplicationReleases.Add(new WorkloadApplicationRelease(PluginPoolApplication.TypeId, version, manifest ?? "{}", clock.UtcNow));
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var row = WorkloadInstance.Create(Guid.NewGuid(), application.Id, PluginPoolApplication.TypeId, PoolWorkloadId, clock.UtcNow);
        row.SetProvider(DockerProvider.Id, clock.UtcNow);
        workloadInstances.ListByPluginInstanceAsync(application.Id, Arg.Any<CancellationToken>()).Returns([row]);
        var group = WorkloadGroup.Record(PluginPoolApplication.TypeId, ApplicationManifestSource.SourceKey, version, clock.UtcNow);
        groups.GetAsync(PluginPoolApplication.TypeId, Arg.Any<CancellationToken>()).Returns(group);
        requirements.ForUpdateAsync(
                application.Id, Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string?>?>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Read(RequiredByThePool()));
        return application;
    }

    private async Task<(WorkloadApplication Application, WorkloadPrivilegeRequirements Running, WorkloadPrivilegeRequirements Next)>
        RunningWithANewDeviceAsync(ReeveDbContext db)
    {
        var running = RequiredByTheBuild()["matter-bridge"] with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/old" } };
        var next = RequiredByTheBuild()["matter-bridge"] with { DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/new" } };
        var application = await SeedRunningAsync(db, RunningVersion, consent: Consent(running));
        Requires(application.Id, next);
        return (application, running, next);
    }

    private IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> RequiredByTheBuild()
        => WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            catalog.Find(TypeId)!.Deployment, null, DockerProvider.Descriptor).Workloads;

    private static ConsentedDeploymentProfile Consent(WorkloadPrivilegeRequirements requirements)
        => new(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { ["matter-bridge"] = requirements });

    private void Requires(Guid applicationId, WorkloadPrivilegeRequirements needs)
        => requirements.ForUpdateAsync(
                applicationId, Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string?>?>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Read(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal) { ["matter-bridge"] = needs }));

    private static WorkloadRequirementsResult Read(IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> after)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = after,
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [],
            RemovedWorkloadIds = [],
            Fingerprint = Fingerprint,
        });

    private void RunsVersion(string version)
    {
        var group = WorkloadGroup.Record(TypeId, ApplicationManifestSource.SourceKey, version, clock.UtcNow);
        groups.GetAsync(TypeId, Arg.Any<CancellationToken>()).Returns(group);
    }

    private async Task<WorkloadApplication> SeedRunningAsync(
        ReeveDbContext db,
        string version,
        IReadOnlyDictionary<string, string?>? parameters = null,
        ConsentedDeploymentProfile? consent = null,
        bool enabled = true,
        string? manifest = null)
    {
        var application = new WorkloadApplication(
            Guid.NewGuid(), TypeId, "Matter bridge",
            consent ?? WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
                catalog.Find(TypeId)!.Deployment, null, DockerProvider.Descriptor),
            ActorId, clock.UtcNow);
        application.SetEnabled(enabled, clock.UtcNow);
        db.WorkloadApplications.Add(application);
        if (manifest is not null)
        {
            db.WorkloadApplicationReleases.Add(new WorkloadApplicationRelease(TypeId, version, manifest, clock.UtcNow));
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var row = Row(Guid.NewGuid(), application.Id);
        row.SetProvider(DockerProvider.Id, clock.UtcNow);
        row.SetResolvedParameters(parameters, clock.UtcNow);
        workloadInstances.ListByPluginInstanceAsync(application.Id, Arg.Any<CancellationToken>()).Returns([row]);
        RunsVersion(version);
        requirements.ForUpdateAsync(
                application.Id, Arg.Any<string>(), Arg.Any<IReadOnlyDictionary<string, string?>?>(),
                Arg.Any<IReadOnlyCollection<string>?>(), Arg.Any<CancellationToken>())
            .Returns(Read(RequiredByTheBuild()));
        return application;
    }

    private static ApplicationUpdateRequest UpdateRequest(string fingerprint) => new() { RequirementsFingerprint = fingerprint };

    private WorkloadInstance Row(Guid id, Guid applicationId)
        => WorkloadInstance.Create(id, applicationId, TypeId, "matter-bridge", clock.UtcNow);

    [Fact]
    public async Task A_pool_replica_change_without_workloads_approve_is_refused_and_writes_no_parameters()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_replica_change_without_workloads_approve_is_refused_and_writes_no_parameters));
        var application = await SeedPoolAsync(db, "garage", Version);
        PoolRows(application.Id, new Dictionary<string, string?>());
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.EnsurePermissionAsync(ActorId, PermissionCodes.WorkloadsApprove, Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new UnauthorizedAccessException()));
        var recorded = false;

        var change = () => Service(db, authorization).SetPluginPoolReplicasAsync(
            ActorId, application.Id, 3, _ => { recorded = true; return Task.CompletedTask; }, CancellationToken.None);

        await change.Should().ThrowAsync<UnauthorizedAccessException>();
        await lifecycle.DidNotReceiveWithAnyArgs().SetParametersAsync(default, default!, default);
        recorded.Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_replica_change_while_the_pool_is_updated_is_busy_and_writes_no_parameters()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_replica_change_while_the_pool_is_updated_is_busy_and_writes_no_parameters));
        var application = await SeedPoolAsync(db, "garage", Version);
        PoolRows(application.Id, new Dictionary<string, string?>());
        activeIntents.GetActiveIntentIdAsync(application.Id, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var recorded = false;

        var change = () => Service(db).SetPluginPoolReplicasAsync(
            ActorId, application.Id, 3, _ => { recorded = true; return Task.CompletedTask; }, CancellationToken.None);

        (await change.Should().ThrowAsync<ApplicationRefusedException>()).Which.Code.Should().Be(ApplicationRefusedException.Busy);
        await lifecycle.DidNotReceiveWithAnyArgs().SetParametersAsync(default, default!, default);
        recorded.Should().BeFalse();
    }

    [Fact]
    public async Task A_pool_replica_change_gives_each_workload_its_parameters_with_the_count_and_then_records_it()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_replica_change_gives_each_workload_its_parameters_with_the_count_and_then_records_it));
        var application = await SeedPoolAsync(db, "garage", Version);
        var rows = PoolRows(
            application.Id,
            new Dictionary<string, string?> { ["security.runAsUser"] = "1654" },
            new Dictionary<string, string?> { ["security.runAsUser"] = "1655", ["workload.replicas"] = "5" });
        var recordedAfterParameters = false;

        await Service(db).SetPluginPoolReplicasAsync(
            ActorId, application.Id, 3,
            _ =>
            {
                recordedAfterParameters = lifecycle.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IWorkloadLifecycleService.SetParametersAsync)) == 2;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        await lifecycle.Received(1).SetParametersAsync(
            rows[0].Id,
            Arg.Is<IReadOnlyDictionary<string, string?>>(parameters => parameters["workload.replicas"] == "3" && parameters["security.runAsUser"] == "1654"),
            Arg.Any<CancellationToken>());
        await lifecycle.Received(1).SetParametersAsync(
            rows[1].Id,
            Arg.Is<IReadOnlyDictionary<string, string?>>(parameters => parameters["workload.replicas"] == "3" && parameters["security.runAsUser"] == "1655"),
            Arg.Any<CancellationToken>());
        recordedAfterParameters.Should().BeTrue();
    }

    [Fact]
    public async Task A_pool_replica_change_from_a_workload_that_stores_three_to_one_still_reaches_the_workload()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_replica_change_from_a_workload_that_stores_three_to_one_still_reaches_the_workload));
        var application = await SeedPoolAsync(db, "garage", Version);
        var rows = PoolRows(application.Id, new Dictionary<string, string?> { ["workload.replicas"] = "3" });

        await Service(db).SetPluginPoolReplicasAsync(ActorId, application.Id, 1, _ => Task.CompletedTask, CancellationToken.None);

        await lifecycle.Received(1).SetParametersAsync(
            rows[0].Id,
            Arg.Is<IReadOnlyDictionary<string, string?>>(parameters => !parameters.ContainsKey("workload.replicas")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_pool_bound_to_a_provider_that_runs_replicas_is_offered_them_while_another_provider_is_effective()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_pool_bound_to_a_provider_that_runs_replicas_is_offered_them_while_another_provider_is_effective));
        var application = await SeedPoolAsync(db, "garage", Version);
        var rows = PoolRows(application.Id, new Dictionary<string, string?>());
        rows[0].SetProvider(KubernetesProvider.Id, clock.UtcNow);

        var bound = await Service(db).PluginPoolReplicaSupportAsync(application.Id, CancellationToken.None);
        var unbound = await Service(db).PluginPoolReplicaSupportAsync(null, CancellationToken.None);

        bound.Should().BeOfType<PoolReplicaSupport.Offered>();
        unbound.Should().BeOfType<PoolReplicaSupport.NotOffered>();
    }

    private WorkloadInstance[] PoolRows(Guid applicationId, params IReadOnlyDictionary<string, string?>[] parameters)
    {
        var rows = parameters.Select(resolved =>
        {
            var row = WorkloadInstance.Create(Guid.NewGuid(), applicationId, PluginPoolApplication.TypeId, PoolWorkloadId, clock.UtcNow);
            row.SetProvider(DockerProvider.Id, clock.UtcNow);
            row.SetResolvedParameters(resolved, clock.UtcNow);
            return row;
        }).ToArray();
        workloadInstances.ListByPluginInstanceAsync(applicationId, Arg.Any<CancellationToken>()).Returns(rows);
        return rows;
    }

    private void RequireTheTypeOf(string typeId)
    {
        var required = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            catalog.Find(typeId)!.Deployment, null, DockerProvider.Descriptor).Workloads;
        requirements.ForInstallAsync(Arg.Any<WorkloadInstallRequirementsQuery>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = required,
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = Fingerprint,
            }));
    }

    private static ApplicationDeployRequest Request(string fingerprint) => new() { RequirementsFingerprint = fingerprint };

    private static WorkloadWriteTransaction Writes(ReeveDbContext db) => new(
        db,
        new WorkloadsDbContext(
            new DbContextOptionsBuilder<WorkloadsDbContext>().UseNpgsql(db.Database.GetConnectionString()).Options,
            new WorkloadsStoreOptions()),
        NullLogger<WorkloadWriteTransaction>.Instance);

    private WorkloadApplicationService Service(ReeveDbContext db, IAuthorizationService? authorization = null)
    {
        var settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = DockerProvider.Id,
            AutoDetected = false,
            Providers = [],
        });
        var providers = Substitute.For<IWorkloadProviderRegistry>();
        providers.Describe(DockerProvider.Id).Returns(DockerProvider.Descriptor);
        providers.Describe(KubernetesProvider.Id).Returns(KubernetesProvider.Descriptor);

        return new WorkloadApplicationService(
            db,
            catalog,
            preview,
            requirements,
            lifecycle,
            updates,
            activeIntents,
            intents,
            workloadInstances,
            groups,
            Substitute.For<IWorkloadProviderSwitchGate>(),
            settings,
            providers,
            pins,
            enforcer,
            authorization ?? Substitute.For<IAuthorizationService>(),
            capabilities,
            Substitute.For<IAuditWriter>(),
            clock,
            Writes(db),
            reconcileNudge,
            NullLogger<WorkloadApplicationService>.Instance);
    }
}
