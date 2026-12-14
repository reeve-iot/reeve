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
using Reeve.Infrastructure.Applications;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core;
using Reeve.Workloads.Providers.Docker;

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

    public WorkloadApplicationServiceTests()
    {
        clock.UtcNow.Returns(new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));
        capabilities.IsOn(Arg.Any<CapabilitySwitch>()).Returns(true);
        workloadInstances.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<WorkloadInstance>());
        lifecycle.MaterializeAsync(Arg.Any<WorkloadGroupInstall>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadMaterializeResult.Materialized);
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
    public async Task Stopping_an_application_records_it_and_holds_its_workloads()
    {
        await using var db = TestDbContextFactory.Create(nameof(Stopping_an_application_records_it_and_holds_its_workloads));
        var deployed = await Service(db).DeployAsync(ActorId, TypeId, Request(Fingerprint), CancellationToken.None);

        var stopped = await Service(db).SetEnabledAsync(ActorId, deployed.Id, enabled: false, CancellationToken.None);

        stopped.Enabled.Should().BeFalse();
        await enforcer.Received(1).EnforceAsync(
            Arg.Is<Reeve.Domain.Applications.WorkloadApplication>(application => application.Id == deployed.Id && !application.IsEnabled),
            Arg.Any<CancellationToken>());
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

        var deploy = () => Service(db).DeployAsync(ActorId, "media-plane", Request(Fingerprint), CancellationToken.None);

        await deploy.Should().ThrowAsync<ApplicationNotFoundException>();
    }

    private static ApplicationDeployRequest Request(string fingerprint) => new() { RequirementsFingerprint = fingerprint };

    private WorkloadApplicationService Service(ReeveDbContext db)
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
        var pins = Substitute.For<IAttachmentPinBuilder>();
        pins.PinsAsync(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<string>>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, WorkloadAttachmentPin>() as IReadOnlyDictionary<string, WorkloadAttachmentPin>);

        return new WorkloadApplicationService(
            db,
            catalog,
            Substitute.For<IWorkloadInstallPreviewService>(),
            requirements,
            lifecycle,
            workloadInstances,
            groups,
            Substitute.For<IWorkloadProviderSwitchGate>(),
            settings,
            providers,
            pins,
            enforcer,
            Substitute.For<IAuthorizationService>(),
            capabilities,
            Substitute.For<IAuditWriter>(),
            clock,
            NullLogger<WorkloadApplicationService>.Instance);
    }
}
