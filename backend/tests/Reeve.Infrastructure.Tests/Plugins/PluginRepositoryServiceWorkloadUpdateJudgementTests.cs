using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Plugins;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Providers;
using Reeve.Infrastructure.Repositories;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Update;
using Xunit;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using HostDiff = Reeve.Contracts.Workloads.WorkloadUpdateDiffResponse;
using Reeve.Infrastructure.Cluster.Mutex;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWorkloadUpdateJudgementTests : IDisposable
{
    private const string PluginTypeId = "acme.zwave";
    private const string Version = "2.0.0";
    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid SourceId = new("66666666-6666-6666-6666-666666666666");

    private readonly ReeveDbContext db = new(
        new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly IAuditWriter audit = Substitute.For<IAuditWriter>();
    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();
    private readonly IWorkloadUpdateReviewService review = Substitute.For<IWorkloadUpdateReviewService>();
    private readonly IWorkloadAutoUpdateParkStore park = Substitute.For<IWorkloadAutoUpdateParkStore>();
    private readonly IClusterMutexProvider locks = Substitute.For<IClusterMutexProvider>();
    private readonly Guid actorId = Guid.NewGuid();
    private readonly PluginInstance instance = new(Guid.NewGuid(), PluginTypeId, "Z-Wave", isEnabled: true, At);
    private IDeploymentConsentStore? consentStore;
    private bool withRequirements = true;
    private bool withReview = true;
    private bool withPark = true;

    public PluginRepositoryServiceWorkloadUpdateJudgementTests()
    {
        SystemAdministratorSeed.Add(db);
        rows.ListByPluginInstanceAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        park.ParkAsync(default!, default!, default!, default).ReturnsForAnyArgs(WorkloadAutoUpdateParkOutcome.Parked);
    }

    public void Dispose() => db.Dispose();

    [Fact]
    public async Task An_auto_update_the_permit_clears_is_judged_on_its_requirements()
    {
        ReviewReturns(DeploymentPermitOutcome.AutoApprove);
        RequirementsReturn(("controller", Service()));

        var judged = await JudgeAsync(isAutoUpdate: true);

        judged!.Precondition.RequirementsFingerprint.Should().Be("fp-update");
        judged.Required.Keys.Should().Equal("controller");
        await review.Received(1).ReviewTypeAsync(PluginTypeId, instance.Id, Version, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>());
        await park.DidNotReceiveWithAnyArgs().ParkAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task An_auto_update_the_permit_holds_back_parks_with_its_reasons_and_stages_nothing()
    {
        var reasons = ReviewReturns(DeploymentPermitOutcome.Park, DeploymentParkReasonKind.SecurityEscalation);

        var judged = await JudgeAsync(isAutoUpdate: true);

        judged.Should().BeNull();
        await park.Received(1).ParkAsync(PluginTypeId, Version, reasons, Arg.Any<CancellationToken>());
        await requirements.DidNotReceiveWithAnyArgs().ForUpdateAsync(default, default!, default, default, default);
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.update.workload_intent_started"
                && e.EntityId == instance.Id
                && Json(e.Metadata).Contains("\"outcome\":\"Parked\"")
                && Json(e.Metadata).Contains("\"park\":\"Parked\"")
                && Json(e.Metadata).Contains("SecurityEscalation")),
            Arg.Any<CancellationToken>());
    }

    private (PluginAutoUpdateSubscription Subscription, PluginRepositoryRelease Release) SeedAutoUpdate(bool withWorkloads = true)
    {
        db.PluginRepositories.Add(new PluginRepository(
            SourceId, "registry.example/reeve-plugins/acme.zwave", "Z-Wave", null, true, PluginRepositoryProvider.Oci, actorId, At));
        db.PluginInstances.Add(instance);
        var subscription = new PluginAutoUpdateSubscription(
            Guid.NewGuid(), PluginTypeId, SourceId, "1.0.0", PluginAutoUpdateMode.FollowLatestMinor, At);
        db.PluginAutoUpdateSubscriptions.Add(subscription);
        db.SaveChanges();
        if (withWorkloads)
            rows.ListByPluginInstanceAsync(instance.Id, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([Row("controller")]));
        var release = new PluginRepositoryRelease(
            Guid.NewGuid(), SourceId, Version, At, ManifestJson, "registry.example/reeve-plugins/acme.zwave:2.0.0",
            new string('0', 64), isYanked: false, At);
        return (subscription, release);
    }

    [Fact]
    public async Task A_sync_pass_parks_a_held_back_candidate_before_staging_anything()
    {
        var reasons = ReviewReturns(DeploymentPermitOutcome.Park, DeploymentParkReasonKind.SecurityEscalation);
        var (subscription, release) = SeedAutoUpdate();

        (await Repository().ParkedBeforeStagingAsync(subscription, release, default)).Should().BeTrue();

        await park.Received(1).ParkAsync(PluginTypeId, Version, reasons, Arg.Any<CancellationToken>());
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.update.workload_intent_started" && Json(e.Metadata).Contains("\"park\":\"Parked\"")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_audit_row_of_a_parked_auto_update_carries_the_auto_update_marker_and_an_operator_row_after_it_does_not()
    {
        ReviewReturns(DeploymentPermitOutcome.Park, DeploymentParkReasonKind.SecurityEscalation);
        var (subscription, release) = SeedAutoUpdate();
        var rendered = new List<System.Text.Json.Nodes.JsonNode?>();
        audit.When(writer => writer.WriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()))
            .Do(call => rendered.Add(System.Text.Json.Nodes.JsonNode.Parse(
                Reeve.Infrastructure.Auditing.AuditWriter.Entity(call.Arg<AuditEntry>(), At).MetadataJson!)));

        (await Repository().ParkedBeforeStagingAsync(subscription, release, default)).Should().BeTrue();

        rendered.Should().ContainSingle().Which!["autoUpdate"]!.GetValue<bool>().Should().BeTrue();
        Reeve.Infrastructure.Auditing.AutoUpdateAuditScope.IsActive.Should().BeFalse();
        var operatorRow = Reeve.Infrastructure.Auditing.AuditWriter.Entity(new AuditEntry(actorId, "plugin.update.workload_intent_started",
            "PluginInstance", instance.Id, new { Version, outcome = "Staged" }), At);
        System.Text.Json.Nodes.JsonNode.Parse(operatorRow.MetadataJson!)!.AsObject().ContainsKey("autoUpdate").Should().BeFalse();
    }

    [Fact]
    public async Task A_candidate_already_parked_is_skipped_again_without_another_audit_row()
    {
        ReviewReturns(DeploymentPermitOutcome.Park, DeploymentParkReasonKind.SecurityEscalation);
        park.ParkAsync(default!, default!, default!, default).ReturnsForAnyArgs(WorkloadAutoUpdateParkOutcome.AlreadyParked);
        var (subscription, release) = SeedAutoUpdate();

        (await Repository().ParkedBeforeStagingAsync(subscription, release, default)).Should().BeTrue();

        await audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task A_candidate_the_permit_clears_goes_on_to_the_install()
    {
        ReviewReturns(DeploymentPermitOutcome.AutoApprove);
        var (subscription, release) = SeedAutoUpdate();

        (await Repository().ParkedBeforeStagingAsync(subscription, release, default)).Should().BeFalse();

        await park.DidNotReceiveWithAnyArgs().ParkAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task A_type_with_no_workloads_is_not_judged_before_its_install()
    {
        var (subscription, release) = SeedAutoUpdate(withWorkloads: false);

        (await Repository().ParkedBeforeStagingAsync(subscription, release, default)).Should().BeFalse();

        await review.DidNotReceiveWithAnyArgs().ReviewTypeAsync(default!, default, default!, default, default);
    }

    [Fact]
    public async Task An_auto_update_whose_review_could_not_be_built_parks_with_no_reasons()
    {
        review.ReviewTypeAsync(PluginTypeId, instance.Id, Version, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview { Response = HostDiff.Blocked("unreadable (test)", instance.Id, Version) });

        var judged = await JudgeAsync(isAutoUpdate: true);

        judged.Should().BeNull();
        await park.Received(1).ParkAsync(PluginTypeId, Version, Arg.Is<IReadOnlyList<DeploymentParkReason>>(r => r.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_auto_update_where_one_instance_is_clean_and_a_sibling_is_blocked_parks_instead_of_applying()
    {
        var sibling = Guid.NewGuid();
        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (instance.Id, new WorkloadUpdateReview
            {
                Response = new HostDiff { Ok = true, ModuleInstanceId = instance.Id },
                Permit = new DeploymentPermitDecision { Outcome = DeploymentPermitOutcome.AutoApprove, ParkReasons = [], InformationalNotes = [] },
            }),
            (sibling, new WorkloadUpdateReview { Response = HostDiff.Blocked("unreadable (test)", sibling, Version) }),
        ], instance.Id);
        review.ReviewTypeAsync(PluginTypeId, instance.Id, Version, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(merged);
        RequirementsReturn(("controller", Service()));

        var judged = await JudgeAsync(isAutoUpdate: true);

        judged.Should().BeNull();
        await park.Received(1).ParkAsync(PluginTypeId, Version, Arg.Any<IReadOnlyList<DeploymentParkReason>>(), Arg.Any<CancellationToken>());
        await requirements.DidNotReceiveWithAnyArgs().ForUpdateAsync(default, default!, default, default, default);
    }

    [Fact]
    public async Task Without_a_review_service_an_auto_update_parks_rather_than_applying_unjudged()
    {
        withReview = false;
        RequirementsReturn(("controller", Service()));

        (await JudgeAsync(isAutoUpdate: true)).Should().BeNull();
        await park.Received(1).ParkAsync(PluginTypeId, Version, Arg.Any<IReadOnlyList<DeploymentParkReason>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_a_park_store_an_auto_update_still_stages_nothing_and_says_there_is_no_subscription()
    {
        withPark = false;
        ReviewReturns(DeploymentPermitOutcome.Park, DeploymentParkReasonKind.WorkloadAdded);

        (await JudgeAsync(isAutoUpdate: true)).Should().BeNull();
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => Json(e.Metadata).Contains("\"park\":\"NoSubscription\"")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_operator_update_is_not_held_by_the_permit_and_is_read_with_the_operators_values()
    {
        ReviewReturns(DeploymentPermitOutcome.Park, DeploymentParkReasonKind.SecurityEscalation);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["logLevel"] = "debug" };
        string[] adopt = ["controller"];
        requirements.ForUpdateAsync(instance.Id, Version, values, adopt, Arg.Any<CancellationToken>()).Returns(Found(("controller", Service())));

        var judged = await JudgeAsync(isAutoUpdate: false, values, adopt);

        judged.Should().NotBeNull();
        await review.DidNotReceiveWithAnyArgs().ReviewTypeAsync(default!, default, default!, default, default);
        await park.DidNotReceiveWithAnyArgs().ParkAsync(default!, default!, default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requirements_that_cannot_be_read_refuse_the_update_before_anything_is_staged(bool serviceMissing)
    {
        withRequirements = !serviceMissing;
        requirements.ForUpdateAsync(instance.Id, Version, null, null, Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Invalid("2.0.0 does not resolve (test)"));

        var act = () => JudgeAsync(isAutoUpdate: false);

        var thrown = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        thrown.Reason.Should().Be(PluginRepositoryService.DeploymentInfeasibleReason);
        thrown.Message.Should().Be(serviceMissing
            ? "The requirements of this update could not be read, so it was not staged."
            : "2.0.0 does not resolve (test)");
        await audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.install.failed" && Json(e.Metadata).Contains(PluginRepositoryService.DeploymentInfeasibleReason)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Pins_ride_only_onto_existing_rows_on_an_operator_network_with_names_consented_under_this_source()
    {
        var grant = SeedGrant(names: [("controller", ["net-controller"]), ("added", ["net-added"]), ("cluster", ["net-cluster"])]);
        SeedGrant(sourceId: Guid.NewGuid(), installedVersion: null, names: [("other-source", ["net-other"])]);
        rows.ListByPluginInstanceAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([Row("controller"), Row("cluster"), Row("other-source")]));
        RequirementsReturn(
            ("controller", Operator()), ("added", Operator()), ("cluster", Service()), ("other-source", Operator()));

        var judged = await JudgeAsync(isAutoUpdate: false, grant: grant);

        judged!.Precondition.AttachmentPins.Keys.Should().Equal("controller");
        judged.Precondition.AttachmentPins["controller"].Should().BeEquivalentTo(new
        {
            AttachmentNames = new[] { "net-controller" },
        });
        judged.Required.Keys.Should().BeEquivalentTo("controller", "added", "cluster", "other-source");
    }

    [Fact]
    public async Task An_update_onto_the_same_names_stays_covered()
    {
        var grant = SeedGrant(
            profile: [("controller", Operator())],
            names: [("controller", ["lan-b", "lan-a"])]);
        rows.ListByPluginInstanceAsync(instance.Id, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([Row("controller")]));
        RequirementsReturn(("controller", Operator()));

        var judged = await JudgeAsync(isAutoUpdate: false, grant: grant);

        var pin = judged!.Precondition.AttachmentPins.Should().ContainKey("controller").WhoseValue;
        pin.AttachmentNames.Should().Equal(["lan-b", "lan-a"], "the update stays on the consented names");
        judged.Required["controller"].Should().BeEquivalentTo(Operator());
    }

    [Fact]
    public async Task An_operator_update_records_what_consent_does_not_cover_and_keeps_what_it_does()
    {
        var grant = SeedGrant(profile: [("covered", Service() with { Privileged = true }), ("narrower", Service())]);

        await Repository().RecordUpdateConsentAsync(
            grant, Required(("covered", Service()), ("narrower", Service() with { Privileged = true }), ("added", Service())),
            NoAttachmentNames, onlyMissing: false, default);

        var recorded = await StoredProfileAsync();
        recorded["covered"].Privileged.Should().BeTrue();
        recorded["narrower"].Privileged.Should().BeTrue("the operator approved the update for what it needs");
        recorded.Should().ContainKey("added");
    }

    [Fact]
    public async Task A_staged_update_keeps_the_consent_it_replaced_so_a_rollback_can_put_it_back()
    {
        var seeded = SeedGrant(profile: [("controller", Service())]);
        var staged = db.PluginGrants.Single(g => g.Id == seeded.Id);
        staged.SetGrantsForUpdate([PluginPermissions.WorkloadsDeploy], [], [], "2.0.0", At);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        await Repository().RecordUpdateConsentAsync(
            seeded, Required(("controller", Service() with { Privileged = true })), NoAttachmentNames, onlyMissing: false, default);

        db.ChangeTracker.Clear();
        var point = db.PluginGrants.AsNoTracking().Single(g => g.Id == seeded.Id).UpdateRestorePoint()!;
        Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.DeserializeProfile(point.PriorConsent)!
            .Workloads["controller"].Privileged.Should().BeFalse();
        Reeve.Infrastructure.Workloads.Consent.ConsentColumnJson.DeserializeProfile(point.StagedConsent)!
            .Workloads["controller"].Privileged.Should().BeTrue();
    }

    [Fact]
    public async Task An_unattended_update_records_only_workloads_with_no_entry()
    {
        var grant = SeedGrant(profile: [("suspended", Service())]);

        await Repository().RecordUpdateConsentAsync(
            grant, Required(("suspended", Service() with { Privileged = true }), ("added", Service())), NoAttachmentNames, onlyMissing: true, default);

        var recorded = await StoredProfileAsync();
        recorded["suspended"].Privileged.Should().BeFalse("widening it would lift a hold nobody approved");
        recorded.Should().ContainKey("added");
    }

    [Fact]
    public async Task An_operator_update_records_the_networks_it_was_consented_on_even_when_the_privileges_are_covered()
    {
        var grant = SeedGrant(profile: [("controller", Operator())]);

        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Operator())), Names(("controller", ["lan-b"])), onlyMissing: false, default);

        (await StoredAttachmentNamesAsync())["controller"].Should().Equal("lan-b");
    }

    [Fact]
    public async Task An_update_staged_on_the_operator_network_with_no_names_given_keeps_the_recorded_networks()
    {
        var grant = SeedGrant(profile: [("controller", Operator())]);
        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Operator())), Names(("controller", ["lan-a"])), onlyMissing: false, default);

        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Operator())), NoAttachmentNames, onlyMissing: false, default);

        (await StoredAttachmentNamesAsync())["controller"].Should().Equal(["lan-a"], "the staged spec is still on that network");
    }

    [Fact]
    public async Task An_update_staged_off_the_operator_network_drops_the_recorded_networks()
    {
        var grant = SeedGrant(profile: [("controller", Operator())]);
        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Operator())), Names(("controller", ["lan-a"])), onlyMissing: false, default);

        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Service())), Names(("controller", ["lan-a"])), onlyMissing: false, default);

        (await StoredAttachmentNamesAsync()).Should().NotContainKey("controller");
    }

    [Fact]
    public async Task An_unattended_update_leaves_the_recorded_networks_of_a_recorded_workload_alone()
    {
        var grant = SeedGrant(profile: [("controller", Operator())]);
        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Operator())), Names(("controller", ["lan-a"])), onlyMissing: false, default);

        await Repository().RecordUpdateConsentAsync(
            grant, Required(("controller", Operator())), Names(("controller", ["lan-b"])), onlyMissing: true, default);

        (await StoredAttachmentNamesAsync())["controller"].Should().Equal(["lan-a"], "nobody consented to the other network");
    }

    [Fact]
    public async Task An_unattended_update_with_every_workload_recorded_writes_nothing()
    {
        var grant = SeedGrant(profile: [("controller", Service())]);
        consentStore = Substitute.For<IDeploymentConsentStore>();
        consentStore.GetProfileAsync(SourceId, PluginTypeId, Arg.Any<CancellationToken>())
            .Returns(new ConsentedDeploymentProfile(Required(("controller", Service()))));

        await Repository().RecordUpdateConsentAsync(grant, Required(("controller", Service() with { Privileged = true })), NoAttachmentNames, onlyMissing: true, default);

        await consentStore.DidNotReceiveWithAnyArgs().WidenProfileAsync(default, default!, default!, default, default);
    }

    [Fact]
    public async Task A_grant_that_no_longer_permits_deployment_records_nothing()
    {
        var grant = SeedGrant(profile: [("controller", Service())], permitsDeployment: false);
        consentStore = Substitute.For<IDeploymentConsentStore>();

        await Repository().RecordUpdateConsentAsync(grant, Required(("added", Service())), NoAttachmentNames, onlyMissing: false, default);

        consentStore.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_consent_record_that_fails_leaves_the_staged_update_standing()
    {
        var grant = SeedGrant();
        consentStore = Substitute.For<IDeploymentConsentStore>();
        consentStore.WidenProfileAsync(default, default!, default!, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("db (test)"));

        var act = () => Repository().RecordUpdateConsentAsync(grant, Required(("added", Service())), NoAttachmentNames, onlyMissing: false, default);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Cancellation_while_recording_consent_is_not_swallowed()
    {
        var grant = SeedGrant();
        consentStore = Substitute.For<IDeploymentConsentStore>();
        consentStore.WidenProfileAsync(default, default!, default!, default, default).ThrowsAsyncForAnyArgs(new OperationCanceledException());

        var act = () => Repository().RecordUpdateConsentAsync(grant, Required(("added", Service())), NoAttachmentNames, onlyMissing: false, default);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_held_update_start_key_refuses_as_retryable_and_does_not_claim_nothing_changed()
    {
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();
        locks.TryAcquireAsync("plugin-update-start:acme.zwave", Arg.Any<CancellationToken>()).Returns((IClusterMutex?)null);

        var act = () => Repository().HoldUpdateStartAsync(PluginTypeId, instance.Id, isAutoUpdate: true, default);

        var refusal = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        refusal.Reason.Should().Be(PluginInstallFailedException.InstallInProgressReason);
        refusal.Message.Should().Contain("being deleted").And.Contain("grant was saved").And.NotContain("Nothing was changed");
    }

    [Fact]
    public async Task An_instance_deleted_before_the_update_start_refuses_and_releases_the_key()
    {
        var handle = Substitute.For<IClusterMutex>();
        locks.TryAcquireAsync("plugin-update-start:acme.zwave", Arg.Any<CancellationToken>()).Returns(handle);

        var act = () => Repository().HoldUpdateStartAsync(PluginTypeId, instance.Id, isAutoUpdate: false, default);

        var refusal = (await act.Should().ThrowAsync<PluginInstallFailedException>()).Which;
        refusal.Reason.Should().Be(PluginInstallFailedException.InstanceDeletedReason);
        refusal.Message.Should().Contain(instance.Id.ToString()).And.Contain("grant was saved").And.Contain("no update was started");
        await handle.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task An_instance_still_there_keeps_the_update_start_key_held()
    {
        db.PluginInstances.Add(instance);
        await db.SaveChangesAsync();
        var handle = Substitute.For<IClusterMutex>();
        locks.TryAcquireAsync("plugin-update-start:acme.zwave", Arg.Any<CancellationToken>()).Returns(handle);

        var held = await Repository().HoldUpdateStartAsync(PluginTypeId, instance.Id, isAutoUpdate: false, default);

        held.Should().BeSameAs(handle);
        await handle.DidNotReceive().DisposeAsync();
    }

    private const string ManifestJson = """
    {
      "pluginTypeId": "acme.zwave",
      "version": "2.0.0",
      "displayName": "Z-Wave",
      "dllAssetName": "Acme.ZWave.dll",
      "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
      "deployment": {
        "schemaVersion": 1,
        "workloads": [
          {
            "id": "controller",
            "displayName": "Controller",
            "image": { "ref": "registry.example.com/acme/zwave", "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000" },
            "kind": "service",
            "health": { "mode": "container" },
            "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
          }
        ]
      }
    }
    """;

    private Task<PluginRepositoryService.JudgedWorkloadUpdate?> JudgeAsync(
        bool isAutoUpdate,
        IReadOnlyDictionary<string, string?>? operatorParameters = null,
        IReadOnlyCollection<string>? adopt = null,
        PluginGrant? grant = null)
    {
        var repo = new PluginRepository(
            SourceId, "registry.example/reeve-plugins/acme.zwave", "Z-Wave", null, true, PluginRepositoryProvider.Oci, actorId, At);
        var release = new PluginRepositoryRelease(
            Guid.NewGuid(), SourceId, Version, At, ManifestJson, "registry.example/reeve-plugins/acme.zwave:2.0.0",
            new string('0', 64), isYanked: false, At);
        return Repository().JudgeWorkloadUpdateAsync(
            actorId, repo, release, PluginRepositoryService.ParseManifest(ManifestJson), instance, grant ?? SeedGrant(),
            operatorParameters, adopt, isAutoUpdate, default);
    }

    private IReadOnlyList<DeploymentParkReason> ReviewReturns(DeploymentPermitOutcome outcome, params DeploymentParkReasonKind[] kinds)
    {
        IReadOnlyList<DeploymentParkReason> reasons =
            [.. kinds.Select(kind => new DeploymentParkReason { Kind = kind, Detail = $"{kind} (test)", Fields = [] })];
        review.ReviewAsync(instance.Id, Version, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview
            {
                Response = new HostDiff { Ok = true },
                Permit = new DeploymentPermitDecision { Outcome = outcome, ParkReasons = reasons, InformationalNotes = [] },
            });
        review.ReviewTypeAsync(PluginTypeId, instance.Id, Version, Arg.Any<DeploymentManifest?>(), Arg.Any<CancellationToken>())
            .Returns(new WorkloadUpdateReview
            {
                Response = new HostDiff { Ok = true },
                Permit = new DeploymentPermitDecision { Outcome = outcome, ParkReasons = reasons, InformationalNotes = [] },
            });
        return reasons;
    }

    private void RequirementsReturn(params (string WorkloadId, WorkloadPrivilegeRequirements Requirements)[] after)
        => requirements.ForUpdateAsync(instance.Id, Version, null, null, Arg.Any<CancellationToken>()).Returns(Found(after));

    private static WorkloadRequirementsResult Found(params (string WorkloadId, WorkloadPrivilegeRequirements Requirements)[] after)
        => WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
        {
            After = Required(after),
            Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
            AddedWorkloadIds = [],
            RemovedWorkloadIds = [],
            Fingerprint = "fp-update",
        });

    private static WorkloadPrivilegeRequirements Service() => new() { Kind = WorkloadKind.Service };

    private static WorkloadPrivilegeRequirements Operator() => Service() with { NetworkMode = WorkloadNetworkMode.OperatorNetwork };

    private static Dictionary<string, WorkloadPrivilegeRequirements> Required(
        params (string WorkloadId, WorkloadPrivilegeRequirements Requirements)[] entries)
        => entries.ToDictionary(e => e.WorkloadId, e => e.Requirements, StringComparer.Ordinal);

    private WorkloadInstance Row(string workloadId) => WorkloadInstance.Create(Guid.NewGuid(), instance.Id, PluginTypeId, workloadId, At);

    private PluginGrant SeedGrant(
        (string WorkloadId, WorkloadPrivilegeRequirements Requirements)[]? profile = null,
        Guid? sourceId = null,
        string? installedVersion = "1.0.0",
        bool permitsDeployment = true,
        (string WorkloadId, string[] Names)[]? names = null)
    {
        var grant = new PluginGrant(
            sourceId ?? SourceId, PluginTypeId, permitsDeployment ? [PluginPermissions.WorkloadsDeploy] : [], [], [], At, installedVersion: installedVersion);
        if (profile is not null || names is not null)
        {
            grant.SetConsentedProfile(new ConsentedDeploymentProfile(Required(profile ?? []))
            {
                AttachmentNames = Names(names ?? []),
            }, At);
        }

        db.PluginGrants.Add(grant);
        db.SaveChanges();
        db.ChangeTracker.Clear();
        return grant;
    }

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> NoAttachmentNames =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

    private static Dictionary<string, IReadOnlyList<string>> Names(params (string WorkloadId, string[] Names)[] entries)
        => entries.ToDictionary(e => e.WorkloadId, e => (IReadOnlyList<string>)e.Names, StringComparer.Ordinal);

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> StoredAttachmentNamesAsync()
    {
        db.ChangeTracker.Clear();
        return (await new GrantDeploymentConsentStore(db).GetProfileAsync(SourceId, PluginTypeId, default))!.AttachmentNames;
    }

    private async Task<IReadOnlyDictionary<string, WorkloadPrivilegeRequirements>> StoredProfileAsync()
    {
        db.ChangeTracker.Clear();
        return (await new GrantDeploymentConsentStore(db).GetProfileAsync(SourceId, PluginTypeId, default))!.Workloads;
    }

    private static string Json(object? metadata) => System.Text.Json.JsonSerializer.Serialize(metadata);

    private PluginRepositoryService Repository()
    {
        var pluginsOptions = Options.Create(new PluginsOptions { CustomPluginsDirectory = Path.GetTempPath() });
        var hostPolicy = new RepositoryHostPolicy(Options.Create(new RepositoryHostPolicyOptions { AllowedHosts = ["registry.example"] }));
        var httpFactory = Substitute.For<System.Net.Http.IHttpClientFactory>();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        var store = consentStore ?? Reeve.Workloads.Testing.HostModuleStore.ConsentStore(db);

        return new PluginRepositoryService(
            db, new DbTrustedKeysSource(db), new TrustedKeysFeature(),
            store,
            Substitute.For<IAuthorizationService>(),
            audit,
            Substitute.For<IPluginInstanceManager>(),
            Reeve.Infrastructure.Tests.IntegrationSettingsStoreTestFactory.Create(db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigReader>(),
            Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriter>(),
            Substitute.For<Reeve.Application.Secrets.ISecretProviderRegistry>(),
            locks,
            pluginsOptions,
            clock,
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
            Substitute.For<IWorkloadUpdateInitiator>(),
            rows,
            new Reeve.Workloads.Core.WorkloadParameterSecretCodec(Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("test")),
            NullLogger<PluginRepositoryService>.Instance,
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEvaluator>(),
            Substitute.For<Reeve.Workloads.Abstractions.Network.INetworkAttachmentEnumerationService>(),
            new Reeve.Infrastructure.Workloads.Consent.AttachmentPinBuilder(),
            Substitute.For<Reeve.Application.Versioning.ICompatibilityEnforcer>(),
            new Reeve.Plugins.Testing.TestPluginArtifactStore(),
            new Reeve.Infrastructure.Workloads.NoWorkloadProviderRegistry(),
            workloadRequirements: withRequirements ? requirements : null,
            updateReview: withReview ? review : null,
            autoUpdatePark: withPark ? park : null,
            configWriteCoordinator: NSubstitute.Substitute.For<Reeve.Infrastructure.Integrations.IInstanceConfigWriteCoordinator>(),
            rejectedOciTags: new Reeve.Infrastructure.Plugins.RejectedOciTagMemo(),
            hostBuilds: Substitute.For<Reeve.Application.Abstractions.IHostBuildConsensus>(),
            rollFleet: Substitute.For<Reeve.Application.Abstractions.IPluginRollFleetGate>(),
            activeUpdates: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(),
            typeActivationGate: new Reeve.Infrastructure.Plugins.PluginTypeActivationGate(),
            consentEnforcer: null,
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(),
            safeModeState: new Reeve.Application.Bootstrap.SafeModeState(false, null),
            pluginInstallGate: new Reeve.Infrastructure.Plugins.PluginInstallInFlight(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysRevalidation: NSubstitute.Substitute.For<Reeve.Infrastructure.Plugins.ITrustedKeysRevalidationSignal>(),
            indexesConfig: NSubstitute.Substitute.For<Reeve.Application.Configuration.IFeatureConfig<Reeve.Application.Configuration.IndexesConfig>>(),
            replicaPhase: NSubstitute.Substitute.For<Reeve.Cluster.IReplicaPhase>(),
            capabilities: Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, providerSwitchGate: NSubstitute.Substitute.For<Reeve.Application.Workloads.IWorkloadProviderSwitchGate>());
    }
}
