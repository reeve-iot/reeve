using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Update;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Core;
using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;
using Xunit;
using static Reeve.Workloads.DeploymentFixtures.DeploymentManifestBuilder;
using WorkloadNetworkMode = Reeve.Workloads.Abstractions.Contracts.WorkloadNetworkMode;
using WorkloadOrchestratorSettings = Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettings;
using WorkloadOrchestratorSettingsResponse = Reeve.Workloads.Abstractions.Contracts.WorkloadOrchestratorSettingsResponse;
using WorkloadProviderId = Reeve.Workloads.Abstractions.Contracts.WorkloadProviderId;
using LibraryDiff = Reeve.Workloads.Abstractions.Contracts.WorkloadUpdateDiffResponse;
using LibraryResources = Reeve.Workloads.Abstractions.Contracts.WorkloadUpdateResourceValues;
using LibraryWorkloadDiff = Reeve.Workloads.Abstractions.Contracts.WorkloadUpdateWorkloadDiff;

namespace Reeve.Infrastructure.Tests.Workloads.Update;

public sealed class WorkloadUpdateReviewServiceTests
{
    private const string ModuleId = "acme.zwave";
    private const string SourceKey = "44444444-4444-4444-4444-444444444444";
    private const string Version = "2.0.0";
    private const string Unreadable =
        "The update diff could not be computed. The candidate release could not be resolved — the update is blocked until it can be previewed.";
    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid InstanceId = Guid.NewGuid();

    private readonly IWorkloadUpdateReadService updates = Substitute.For<IWorkloadUpdateReadService>();
    private readonly IWorkloadRequirementsService requirements = Substitute.For<IWorkloadRequirementsService>();
    private readonly IWorkloadInstanceRepository rows = Substitute.For<IWorkloadInstanceRepository>();
    private readonly IWorkloadGroupRepository modules = Substitute.For<IWorkloadGroupRepository>();
    private readonly IWorkloadGroupManifestSource manifests = Substitute.For<IWorkloadGroupManifestSource>();
    private readonly IWorkloadOrchestratorSettingsService settings = Substitute.For<IWorkloadOrchestratorSettingsService>();
    private readonly IWorkloadProviderRegistry providers = Substitute.For<IWorkloadProviderRegistry>();
    private readonly ScriptedContributor contributor = new();
    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql("Host=localhost;Database=unused").Options);

    public WorkloadUpdateReviewServiceTests()
    {
        rows.ListByPluginInstanceAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([]));
        settings.GetAsync(Arg.Any<CancellationToken>()).Returns(new WorkloadOrchestratorSettingsResponse
        {
            Settings = new WorkloadOrchestratorSettings(),
            EffectiveProvider = KubernetesProvider.Id,
            AutoDetected = true,
            Providers = [],
        });
        providers.Describe(Arg.Any<WorkloadProviderId>()).Returns(KubernetesProvider.Descriptor);
    }

    private WorkloadUpdateReviewService Service() => new(
        updates, requirements, rows, modules, manifests, settings, providers, contributor,
        db, NullLogger<WorkloadUpdateReviewService>.Instance);

    [Fact]
    public void Type_merge_ors_approval_and_preserves_each_instances_review()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true, RequiresApprove = false })),
            (b, TypeReview(b, new WorkloadUpdateDiffResponse { Ok = true, RequiresApprove = true })),
        ], a);

        merged.Response.RequiresApprove.Should().BeTrue();
        merged.Response.Instances.Should().SatisfyRespectively(
            row => { row.ModuleInstanceId.Should().Be(a); row.Ok.Should().BeTrue(); row.RequiresApprove.Should().BeFalse(); },
            row => { row.ModuleInstanceId.Should().Be(b); row.Ok.Should().BeTrue(); row.RequiresApprove.Should().BeTrue(); });
    }

    [Fact]
    public void Type_merge_returns_the_first_blocked_instance_result()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var blocked = WorkloadUpdateDiffResponse.Blocked("B could not be reviewed", b, Version);

        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true })),
            (b, TypeReview(b, blocked)),
        ], a);

        merged.Response.Should().BeEquivalentTo(blocked with
        {
            ModuleInstanceId = a,
            Instances =
            [
                new WorkloadUpdateInstanceReview { ModuleInstanceId = a, Ok = true },
                new WorkloadUpdateInstanceReview { ModuleInstanceId = b, Ok = false, Error = "B could not be reviewed" },
            ],
        });
    }

    [Fact]
    public void Type_merge_ors_flags_and_unions_sorted_notes_and_workload_ids()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse
            {
                Ok = true, AnySecurityEscalation = true, AnyProtocolUnparseable = true,
                InformationalNotes = ["z note", "same"], AddedWorkloadIds = ["z", "same"], RemovedWorkloadIds = ["b"],
            })),
            (b, TypeReview(b, new WorkloadUpdateDiffResponse
            {
                Ok = true, AnyProtocolFloorRaised = true, AnyApiSchemaChanged = true,
                AnyApiSchemaUnparseable = true, AnyNewRequiredParameters = true, AnyAddedWorkloadRequiresApproval = true,
                InformationalNotes = ["a note", "same"], AddedWorkloadIds = ["a", "same"], RemovedWorkloadIds = ["a"],
            })),
        ], a);

        merged.Response.AnySecurityEscalation.Should().BeTrue();
        merged.Response.AnyProtocolFloorRaised.Should().BeTrue();
        merged.Response.AnyProtocolUnparseable.Should().BeTrue();
        merged.Response.AnyApiSchemaChanged.Should().BeTrue();
        merged.Response.AnyApiSchemaUnparseable.Should().BeTrue();
        merged.Response.AnyNewRequiredParameters.Should().BeTrue();
        merged.Response.AnyAddedWorkloadRequiresApproval.Should().BeTrue();
        merged.Response.InformationalNotes.Should().Equal("a note", "same", "z note");
        merged.Response.AddedWorkloadIds.Should().Equal("a", "same", "z");
        merged.Response.RemovedWorkloadIds.Should().Equal("a", "b");
    }

    [Fact]
    public void Type_merge_parks_and_unions_reasons_and_uses_preferred_workloads_or_first_member()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var workloadA = TypeWorkload("a-workload");
        var workloadB = TypeWorkload("b-workload");
        var aReview = TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true, Workloads = [workloadA] },
            Permit(DeploymentPermitOutcome.AutoApprove));
        var bReview = TypeReview(b, new WorkloadUpdateDiffResponse { Ok = true, Workloads = [workloadB] }, Permit(
            DeploymentPermitOutcome.Park,
            new DeploymentParkReason { Kind = DeploymentParkReasonKind.SecurityEscalation, Detail = "escalation", Fields = ["z", "a"] },
            new DeploymentParkReason { Kind = DeploymentParkReasonKind.SecurityEscalation, Detail = "escalation", Fields = ["a", "b"] },
            new DeploymentParkReason { Kind = DeploymentParkReasonKind.ProtocolFloorRaise, Detail = "floor", Fields = ["m"] }));

        var preferred = WorkloadUpdateReviewService.MergeInstanceReviews([(a, aReview), (b, bReview)], b);
        preferred.Response.Workloads.Should().ContainSingle().Which.WorkloadId.Should().Be("b-workload");
        preferred.Permit!.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        preferred.Permit.ParkReasons.Should().HaveCount(2);
        preferred.Permit.ParkReasons.Single(reason => reason.Kind == DeploymentParkReasonKind.SecurityEscalation)
            .Fields.Should().Equal("a", "b", "z");

        var fallback = WorkloadUpdateReviewService.MergeInstanceReviews([(a, aReview), (b, bReview)], Guid.NewGuid());
        fallback.Response.Workloads.Should().ContainSingle().Which.WorkloadId.Should().Be("a-workload");
    }

    [Fact]
    public void Type_merge_with_no_members_returns_the_blocked_no_instance_result()
    {
        var merged = WorkloadUpdateReviewService.MergeInstanceReviews([], null);

        merged.Response.Ok.Should().BeFalse();
        merged.Response.Error.Should().Contain("No workload instance");
    }

    [Fact]
    public void Type_merge_names_the_preferred_instance_even_when_another_member_is_blocked()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true })),
            (b, TypeReview(b, WorkloadUpdateDiffResponse.Blocked("B could not be reviewed", b, Version))),
        ], a);

        merged.Response.ModuleInstanceId.Should().Be(a);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Type_merge_never_lets_a_blocked_member_ride_an_auto_approve_permit(bool blockedIsPreferred)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true }, Permit(DeploymentPermitOutcome.AutoApprove))),
            (b, TypeReview(b, WorkloadUpdateDiffResponse.Blocked("B could not be reviewed", b, Version))),
        ], blockedIsPreferred ? b : a);

        merged.Response.Ok.Should().BeFalse();
        merged.Permit.Should().BeNull("a single blocked review has no permit either, and the park check reads that as park");
        merged.MayApplyUnattended.Should().BeFalse();
    }

    [Fact]
    public void Type_merge_of_a_blocked_member_and_a_parked_member_parks_with_the_reasons()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true }, Permit(DeploymentPermitOutcome.Park,
                new DeploymentParkReason { Kind = DeploymentParkReasonKind.WorkloadAdded, Detail = "added", Fields = ["w"] }))),
            (b, TypeReview(b, WorkloadUpdateDiffResponse.Blocked("B could not be reviewed", b, Version))),
        ], a);

        merged.MayApplyUnattended.Should().BeFalse();
        merged.Permit!.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        merged.Permit.ParkReasons.Should().ContainSingle().Which.Kind.Should().Be(DeploymentParkReasonKind.WorkloadAdded);
    }

    [Fact]
    public void Type_merge_of_clean_members_keeps_the_preferred_instances_auto_approve_permit()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true }, Permit(DeploymentPermitOutcome.AutoApprove))),
            (b, TypeReview(b, new WorkloadUpdateDiffResponse { Ok = true }, Permit(DeploymentPermitOutcome.AutoApprove))),
        ], b);

        merged.MayApplyUnattended.Should().BeTrue();
    }

    [Fact]
    public void Type_merge_sees_every_flag_raised_only_by_a_non_preferred_member()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var merged = WorkloadUpdateReviewService.MergeInstanceReviews(
        [
            (a, TypeReview(a, new WorkloadUpdateDiffResponse { Ok = true })),
            (b, TypeReview(b, new WorkloadUpdateDiffResponse
            {
                Ok = true, AnySecurityEscalation = true, AnyProtocolFloorRaised = true, AnyProtocolUnparseable = true,
                AnyApiSchemaChanged = true, AnyApiSchemaUnparseable = true, AnyNewRequiredParameters = true,
                AnyAddedWorkloadRequiresApproval = true, RequiresApprove = true,
            })),
        ], a);

        merged.Response.AnySecurityEscalation.Should().BeTrue();
        merged.Response.AnyProtocolFloorRaised.Should().BeTrue();
        merged.Response.AnyProtocolUnparseable.Should().BeTrue();
        merged.Response.AnyApiSchemaChanged.Should().BeTrue();
        merged.Response.AnyApiSchemaUnparseable.Should().BeTrue();
        merged.Response.AnyNewRequiredParameters.Should().BeTrue();
        merged.Response.AnyAddedWorkloadRequiresApproval.Should().BeTrue();
        merged.Response.RequiresApprove.Should().BeTrue();
    }

    [Fact]
    public async Task With_no_workload_rows_anywhere_only_the_preferred_instance_is_reviewed()
    {
        var older = Guid.NewGuid();
        ScriptDiff(Diff(Changed()));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));

        var merged = await Service().ReviewMembersAsync([older, InstanceId], InstanceId, Version, Candidate(), default);

        merged.Response.Ok.Should().BeTrue();
        merged.Response.ModuleInstanceId.Should().Be(InstanceId);
        merged.Response.Instances.Should().ContainSingle().Which.ModuleInstanceId.Should().Be(InstanceId);
        merged.MayApplyUnattended.Should().BeTrue("a first deployment previews exactly as a single-instance review did");
        await updates.DidNotReceive().GetDiffPreviewAsync(older, Version, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_no_workload_rows_and_no_known_preferred_instance_the_oldest_is_reviewed(bool unknownPreferred)
    {
        var younger = Guid.NewGuid();
        ScriptDiff(Diff(Changed()));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));

        var merged = await Service().ReviewMembersAsync(
            [InstanceId, younger], unknownPreferred ? Guid.NewGuid() : null, Version, Candidate(), default);

        merged.Response.Instances.Should().ContainSingle().Which.ModuleInstanceId.Should().Be(InstanceId);
        await updates.DidNotReceive().GetDiffPreviewAsync(younger, Version, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task With_workload_rows_on_some_instances_an_instance_without_any_is_not_reviewed()
    {
        var withRows = Guid.NewGuid();
        rows.ListByPluginInstanceAsync(withRows, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>([WorkloadInstance.Create(Guid.NewGuid(), withRows, ModuleId, "w", At)]));
        updates.GetDiffPreviewAsync(withRows, Version, Arg.Any<CancellationToken>()).Returns(new LibraryDiff { Ok = false, Error = "x (test)" });

        var merged = await Service().ReviewMembersAsync([InstanceId, withRows], InstanceId, Version, Candidate(), default);

        merged.Response.Instances.Should().ContainSingle().Which.ModuleInstanceId.Should().Be(withRows);
        merged.Response.ModuleInstanceId.Should().Be(withRows, "the first member with workloads stands in for a preferred one without");
        await updates.DidNotReceive().GetDiffPreviewAsync(InstanceId, Version, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_type_with_no_instance_at_all_is_blocked()
    {
        var merged = await Service().ReviewMembersAsync([], null, Version, Candidate(), default);

        merged.Response.Ok.Should().BeFalse();
        merged.MayApplyUnattended.Should().BeFalse();
    }

    private static WorkloadUpdateReview TypeReview(Guid id, WorkloadUpdateDiffResponse response, DeploymentPermitDecision? permit = null)
        => new() { Response = response with { ModuleInstanceId = id }, Permit = permit };

    private static DeploymentPermitDecision Permit(DeploymentPermitOutcome outcome, params DeploymentParkReason[] reasons)
        => new() { Outcome = outcome, ParkReasons = reasons, InformationalNotes = [] };

    private static WorkloadUpdateWorkloadDiff TypeWorkload(string id) => new()
    {
        WorkloadId = id, IsAdded = false, ToDigest = "sha256:b", SecurityChange = "Unchanged",
        ProtocolFloorRaised = false, ProtocolUnparseable = false,
        ApiSchemaChanged = false, ApiSchemaUnparseable = false, AddedWorkloadRequiresApproval = false,
    };

    [Theory]
    [InlineData("release 2.0.0 is not published (test)", "release 2.0.0 is not published (test)")]
    [InlineData(null, Unreadable)]
    public async Task A_diff_the_library_could_not_compute_is_blocked_with_its_reason(string? error, string expected)
    {
        updates.GetDiffPreviewAsync(InstanceId, Version, Arg.Any<CancellationToken>())
            .Returns(new LibraryDiff { Ok = false, Error = error });

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        AssertBlocked(review, expected);
        await requirements.DidNotReceiveWithAnyArgs().ForUpdateAsync(default, default!, default, default, default);
    }

    [Fact]
    public async Task With_no_candidate_and_no_workload_row_to_find_the_module_by_the_review_is_blocked()
    {
        ScriptDiff(Diff(Changed()));

        var review = await Service().ReviewAsync(InstanceId, Version);

        AssertBlocked(review, Unreadable);
        await manifests.DidNotReceiveWithAnyArgs().GetAtVersionAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task With_no_candidate_and_no_module_row_the_review_is_blocked()
    {
        ScriptDiff(Diff(Changed()));
        SeedRows(Row("w"));

        var review = await Service().ReviewAsync(InstanceId, Version);

        AssertBlocked(review, Unreadable);
    }

    [Fact]
    public async Task A_candidate_the_source_cannot_read_blocks_the_review()
    {
        ScriptDiff(Diff(Changed()));
        SeedRows(Row("w"));
        modules.GetAsync(ModuleId, Arg.Any<CancellationToken>()).Returns(WorkloadGroup.Record(ModuleId, SourceKey, "1.0.0", At));
        manifests.GetAtVersionAsync(SourceKey, ModuleId, Version, Arg.Any<CancellationToken>()).Returns(GroupManifestRead.Unreadable);

        var review = await Service().ReviewAsync(InstanceId, Version);

        AssertBlocked(review, Unreadable);
    }

    [Theory]
    [InlineData(WorkloadRequirementsStatus.NotFound)]
    [InlineData(WorkloadRequirementsStatus.Invalid)]
    public async Task Requirements_that_cannot_be_read_block_the_review_with_the_librarys_reason(WorkloadRequirementsStatus status)
    {
        ScriptDiff(Diff(Changed()));
        requirements.ForUpdateAsync(InstanceId, Version, null, null, Arg.Any<CancellationToken>())
            .Returns(status == WorkloadRequirementsStatus.NotFound
                ? WorkloadRequirementsResult.NotFound("nothing at 2.0.0 (test)")
                : WorkloadRequirementsResult.Invalid("unresolvable (test)"));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        AssertBlocked(review, status == WorkloadRequirementsStatus.NotFound ? "nothing at 2.0.0 (test)" : "unresolvable (test)");
    }

    [Fact]
    public async Task A_review_that_throws_is_blocked_with_a_message_that_names_no_path()
    {
        ScriptDiff(Diff(Changed()));
        rows.ListByPluginInstanceAsync(InstanceId, Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("/var/lib/reeve/secret/path unreadable"));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        AssertBlocked(review, Unreadable);
    }

    [Fact]
    public async Task Cancellation_is_not_read_as_a_blocked_review()
    {
        ScriptDiff(Diff(Changed()));
        rows.ListByPluginInstanceAsync(InstanceId, Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());

        var act = () => Service().ReviewAsync(InstanceId, Version, Candidate());

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_clean_update_may_apply_unattended_and_carries_the_facts_it_was_judged_on()
    {
        var facts = Diff(Changed());
        ScriptDiff(facts);
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        review.Response.Ok.Should().BeTrue();
        review.Response.RequiresApprove.Should().BeFalse();
        review.Permit!.Outcome.Should().Be(DeploymentPermitOutcome.AutoApprove);
        review.MayApplyUnattended.Should().BeTrue();
        review.Facts.Should().BeEquivalentTo(DeploymentPermitFacts.FromPreview(facts, Candidate()));
        contributor.Seen.Should().ContainSingle().Which.Should().BeEquivalentTo(review.Facts);
    }

    [Fact]
    public async Task An_escalating_update_parks_and_requires_approve()
    {
        ScriptDiff(Diff(Changed() with { SecurityChange = nameof(RequirementChangeKind.Escalation), Escalations = ["privileged"] })
            with { AnySecurityEscalation = true });
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode, Privileged = true }));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        review.Response.RequiresApprove.Should().BeTrue();
        review.Permit!.Outcome.Should().Be(DeploymentPermitOutcome.Park);
        review.Permit.ParkReasons.Should().ContainSingle().Which.Kind.Should().Be(DeploymentParkReasonKind.SecurityEscalation);
        review.MayApplyUnattended.Should().BeFalse();
    }

    [Fact]
    public async Task A_contributor_park_blocks_unattended_apply_and_its_notes_reach_the_answer()
    {
        ScriptDiff(Diff(Changed()));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));
        contributor.Contribution = new DeploymentPermitContribution
        {
            ParkReasons = [new DeploymentParkReason { Kind = DeploymentParkReasonKind.ProtocolFloorRaise, Detail = "floor (test)", Fields = ["w"] }],
            InformationalNotes = ["pair contract adopted (test)"],
        };

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        review.MayApplyUnattended.Should().BeFalse();
        review.Response.InformationalNotes.Should().Contain("pair contract adopted (test)");
    }

    [Fact]
    public async Task Without_a_candidate_it_is_read_at_the_source_the_module_row_names()
    {
        ScriptDiff(Diff(Added()));
        SeedRows(Row("w"));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));
        modules.GetAsync(ModuleId, Arg.Any<CancellationToken>()).Returns(WorkloadGroup.Record(ModuleId, SourceKey, "1.0.0", At));
        manifests.GetAtVersionAsync(SourceKey, ModuleId, Version, Arg.Any<CancellationToken>())
            .Returns(new GroupManifestRead(Candidate(Workload("w", privileges: new WorkloadPrivileges { Privileged = true })), Refused: false));

        var review = await Service().ReviewAsync(InstanceId, Version);

        review.Response.Ok.Should().BeTrue();
        review.Response.Workloads.Single().AddedWorkloadRequiresApproval.Should().BeTrue("the read candidate declares it privileged");
    }

    [Fact]
    public async Task A_candidate_the_caller_holds_is_not_read_again()
    {
        ScriptDiff(Diff(Changed()));
        SeedRows(Row("w"));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));

        await Service().ReviewAsync(InstanceId, Version, Candidate());

        await modules.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
        await manifests.DidNotReceiveWithAnyArgs().GetAtVersionAsync(default!, default!, default!, default);
    }

    [Fact]
    public async Task Added_privileges_are_itemized_from_the_requirements_over_the_values_stored_on_the_row()
    {
        var candidate = Candidate(Workload("w", network: new WorkloadNetwork
        {
            Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "net.iot", Description = "IoT" }],
        }, parameters: [new WorkloadParameter { Name = "net.iot", Type = WorkloadParameterType.NetworkAttachment }]));
        ScriptDiff(Diff(Changed()));
        SeedRows(Row("w", new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = "iot-macvlan",
        }));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements
        {
            Kind = WorkloadKind.SingleNode,
            NetworkMode = WorkloadNetworkMode.OperatorNetwork,
            DevicePaths = new HashSet<string>(StringComparer.Ordinal) { "/dev/ttyUSB3" },
        }));

        var review = await Service().ReviewAsync(InstanceId, Version, candidate);

        var items = review.Response.AddedPrivileges("w");
        items.Select(i => i.Code).Should().Equal(
            ConsentPrivilegeCatalog.Codes.Device,
            ConsentPrivilegeCatalog.Codes.NetworkModeOperatorNetwork,
            ConsentPrivilegeCatalog.Codes.NetworkUnfiltered);
        items[0].Label.Should().Contain("/dev/ttyUSB3");
        items[1].Label.Should().Contain(": iot-macvlan", "the attachment names come from the row's stored values");
    }

    [Fact]
    public async Task Added_privileges_are_resolved_for_the_provider_the_row_is_bound_to()
    {
        var candidate = Candidate(Workload("w"));
        ScriptDiff(Diff(Changed()));
        var bound = Row("w");
        bound.SetProvider(ManualProvider.Id, At);
        SeedRows(bound);
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));

        await Service().ReviewAsync(InstanceId, Version, candidate);

        providers.Received().Describe(ManualProvider.Id);
        providers.DidNotReceive().Describe(KubernetesProvider.Id);
    }

    [Fact]
    public async Task An_update_that_adds_an_fs_group_tells_the_operator_the_group()
    {
        ScriptDiff(Diff(Changed()));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode, FsGroup = 4242 }));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        var item = review.Response.AddedPrivileges("w").Should().ContainSingle().Subject;
        item.Code.Should().Be(ConsentPrivilegeCatalog.Codes.FsGroup);
        item.Severity.Should().Be(ConsentSeverity.Danger);
        item.Label.Should().Contain("4242", "the operator is told which group the workload joins");
    }

    [Fact]
    public async Task An_update_that_declares_no_fs_group_shows_no_fs_group_line()
    {
        ScriptDiff(Diff(Changed()));
        ScriptRequirements(("w", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.SingleNode }));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        review.Response.AddedPrivileges("w").Should().BeEmpty();
    }

    [Fact]
    public async Task A_workload_the_requirements_do_not_name_gets_no_items()
    {
        ScriptDiff(Diff(Changed()));
        ScriptRequirements(("another", new WorkloadPrivilegeRequirements { Kind = WorkloadKind.Service, Privileged = true }));

        var review = await Service().ReviewAsync(InstanceId, Version, Candidate());

        review.Response.AddedPrivileges("w").Should().BeEmpty();
    }

    [Fact]
    public void A_workload_on_both_sides_keeps_the_librarys_facts_and_gains_its_coded_privileges()
    {
        var library = Changed() with
        {
            FromDigest = Digest('a'),
            ToDigest = Digest('b'),
            DigestChanged = true,
            SecurityChange = nameof(RequirementChangeKind.Escalation),
            Escalations = ["from the library"],
            Narrowings = ["narrowed"],
            InformationalChanges = ["volume grew"],
            FromExtensions = ReeveDeploymentScenarios.Reeve("1", "1", "1"),
            ToExtensions = ReeveDeploymentScenarios.Reeve("2", "2", "2"),
            NewRequiredParameters = ["token"],
            FromResources = new LibraryResources { RequestsCpu = "100m" },
            ToResources = new LibraryResources { RequestsCpu = "200m" },
            ResourcesChanged = true,
            OperatorResourceOverrides = new LibraryResources { LimitsMemory = "1Gi" },
        };
        var coded = Items(ConsentPrivilegeCatalog.Mdns.Render(), ConsentPrivilegeCatalog.Privileged.Render());

        var response = WorkloadUpdateReviewService.Project(Diff(library), Candidate(), AutoApprove(), Privileges(("w", coded)));

        var projected = response.Workloads.Should().ContainSingle().Subject;
        projected.Should().BeEquivalentTo(library, o => o.ExcludingMissingMembers());
        projected.Should().BeEquivalentTo(new
        {
            FromProtocolVersion = "1",
            ToProtocolVersion = "2",
            ProtocolFloorRaised = true,
            ProtocolUnparseable = false,
            FromApiSchema = "1",
            ToApiSchema = "2",
            ApiSchemaChanged = true,
            ApiSchemaUnparseable = false,
        }, "the axes are Reeve's reading of the two sides' extensions");
        projected.AddedPrivileges.Should().BeSameAs(coded);
        projected.AddedWorkloadRequiresApproval.Should().BeFalse();
    }

    [Fact]
    public void An_added_workload_puts_its_red_items_on_the_escalation_list_and_asks_by_its_declarations()
    {
        var candidate = Candidate(Workload("w", privileges: new WorkloadPrivileges { Privileged = true }));
        var coded = Items(ConsentPrivilegeCatalog.Privileged.Render(), ConsentPrivilegeCatalog.Mdns.Render());

        var response = WorkloadUpdateReviewService.Project(
            Diff(Added() with { Escalations = ["ignored for an added workload"] }), candidate, AutoApprove(), Privileges(("w", coded)));

        var projected = response.Workloads.Single();
        projected.Escalations.Should().Equal(ConsentPrivilegeCatalog.Privileged.Render().Label);
        projected.AddedWorkloadRequiresApproval.Should().BeTrue();
        response.AnyAddedWorkloadRequiresApproval.Should().BeTrue();
        response.RequiresApprove.Should().BeTrue();
    }

    [Fact]
    public void An_added_workload_that_declares_nothing_privileged_needs_no_approval()
    {
        var response = WorkloadUpdateReviewService.Project(Diff(Added()), Candidate(), AutoApprove(), Privileges());

        response.Workloads.Single().AddedWorkloadRequiresApproval.Should().BeFalse();
        response.Workloads.Single().AddedPrivileges.Should().BeEmpty();
        response.AnyAddedWorkloadRequiresApproval.Should().BeFalse();
        response.RequiresApprove.Should().BeFalse();
    }

    [Fact]
    public void A_workload_on_both_sides_is_never_an_added_approval_even_when_privileged()
    {
        var candidate = Candidate(Workload("w", privileges: new WorkloadPrivileges { Privileged = true }));

        var response = WorkloadUpdateReviewService.Project(Diff(Changed()), candidate, AutoApprove(), Privileges());

        response.Workloads.Single().AddedWorkloadRequiresApproval.Should().BeFalse();
        response.RequiresApprove.Should().BeFalse();
    }

    [Theory]
    [InlineData(nameof(WorkloadUpdateDiffResponse.AnySecurityEscalation), true)]
    [InlineData(nameof(WorkloadUpdateDiffResponse.AnyProtocolFloorRaised), true)]
    [InlineData(nameof(WorkloadUpdateDiffResponse.AnyProtocolUnparseable), true)]
    [InlineData(nameof(WorkloadUpdateDiffResponse.AnyApiSchemaChanged), true)]
    [InlineData(nameof(WorkloadUpdateDiffResponse.AnyApiSchemaUnparseable), true)]
    [InlineData(nameof(WorkloadUpdateDiffResponse.AnyNewRequiredParameters), false)]
    public void Each_blocking_axis_asks_for_approve_but_new_parameters_only_prompt(string flag, bool requiresApprove)
    {
        LibraryDiff Axis(WorkloadExtensions from, WorkloadExtensions to)
            => Diff(Changed() with { WorkloadId = "a" }, Changed() with { FromExtensions = from, ToExtensions = to });
        var facts = flag switch
        {
            nameof(WorkloadUpdateDiffResponse.AnySecurityEscalation) => Diff() with { AnySecurityEscalation = true },
            nameof(WorkloadUpdateDiffResponse.AnyProtocolFloorRaised) => Axis(ReeveDeploymentScenarios.Reeve("1", "1"), ReeveDeploymentScenarios.Reeve("2", "2")),
            nameof(WorkloadUpdateDiffResponse.AnyProtocolUnparseable) => Axis(ReeveDeploymentScenarios.Reeve("1", "1"), ReeveDeploymentScenarios.Reeve("x", "1")),
            nameof(WorkloadUpdateDiffResponse.AnyApiSchemaChanged) => Axis(ReeveDeploymentScenarios.Reeve("1", "1", "1"), ReeveDeploymentScenarios.Reeve("1", "1", "2")),
            nameof(WorkloadUpdateDiffResponse.AnyApiSchemaUnparseable) => Axis(ReeveDeploymentScenarios.Reeve("1", "1", "1"), ReeveDeploymentScenarios.Reeve("1", "1", "x")),
            _ => Diff() with { AnyNewRequiredParameters = true },
        };

        var response = WorkloadUpdateReviewService.Project(facts, Candidate(), AutoApprove(), Privileges());

        response.RequiresApprove.Should().Be(requiresApprove);
        typeof(WorkloadUpdateDiffResponse).GetProperty(flag)!.GetValue(response).Should().Be(true);
        response.Should().BeEquivalentTo(facts, o => o.ExcludingMissingMembers().Excluding(d => d.Workloads));
    }

    [Fact]
    public void The_permits_notes_are_the_answers_notes()
    {
        var permit = AutoApprove() with { InformationalNotes = ["one", "two"] };

        var response = WorkloadUpdateReviewService.Project(Diff(), Candidate(), permit, Privileges());

        response.InformationalNotes.Should().BeSameAs(permit.InformationalNotes);
        response.Ok.Should().BeTrue();
    }

    [Theory]
    [InlineData("Escalation", RequirementChangeKind.Escalation)]
    [InlineData("Narrowing", RequirementChangeKind.Narrowing)]
    [InlineData("Unchanged", RequirementChangeKind.Unchanged)]
    [InlineData("SomethingNewer", RequirementChangeKind.Escalation)]
    public void A_security_change_the_host_does_not_know_reads_as_an_escalation(string wire, RequirementChangeKind expected)
    {
        var facts = DeploymentPermitFacts.FromPreview(Diff(Changed() with { SecurityChange = wire }), Candidate());

        facts.Workloads.Single().Security.Should().Be(expected);
    }

    [Fact]
    public void The_preview_facts_carry_every_axis_and_read_the_floor_off_the_candidate()
    {
        var library = Changed() with
        {
            Escalations = ["e"],
            Narrowings = ["n"],
            InformationalChanges = ["v"],
            NewRequiredParameters = ["p"],
            FromExtensions = ReeveDeploymentScenarios.Reeve("1", "1", "1"),
            ToExtensions = ReeveDeploymentScenarios.Reeve("3", "2", "2"),
        };
        var candidate = Candidate(Workload("w", extensions: ReeveDeploymentScenarios.Reeve("3", "2")));

        var facts = DeploymentPermitFacts.FromPreview(Diff(library) with { RemovedWorkloadIds = ["gone"] }, candidate);

        facts.RemovedWorkloadIds.Should().Equal("gone");
        facts.Workloads.Single().Should().BeEquivalentTo(new DeploymentPermitWorkloadFacts
        {
            WorkloadId = "w",
            IsAdded = false,
            Security = RequirementChangeKind.Unchanged,
            EscalatedFields = ["e"],
            NarrowedFields = ["n"],
            VolumeNotes = ["v"],
            NewRequiredParameters = ["p"],
            FromProtocolVersion = "1",
            ToProtocolVersion = "3",
            ToProtocolMinSupported = "2",
            ProtocolFloorRaised = true,
            ProtocolUnparseable = false,
            FromApiSchema = "1",
            ToApiSchema = "2",
            ApiSchemaChanged = true,
            ApiSchemaUnparseable = false,
        });
    }

    [Fact]
    public void The_preview_facts_carry_the_unparseable_axes()
    {
        var library = Changed() with
        {
            FromExtensions = ReeveDeploymentScenarios.Reeve("1", "1", "1"),
            ToExtensions = ReeveDeploymentScenarios.Reeve("x", "1", "y"),
        };

        var facts = DeploymentPermitFacts.FromPreview(Diff(library), Candidate());

        facts.Workloads.Single().Should().BeEquivalentTo(new
        {
            ProtocolFloorRaised = false,
            ProtocolUnparseable = true,
            ApiSchemaChanged = false,
            ApiSchemaUnparseable = true,
        });
    }

    [Fact]
    public void An_unreadable_previous_side_reads_as_undeclared_whatever_it_carries()
    {
        var library = Changed() with
        {
            FromExtensions = ReeveDeploymentScenarios.Reeve("1", "1", "1"),
            ToExtensions = ReeveDeploymentScenarios.Reeve("1", "1", "1"),
            PreviousUnreadable = true,
        };

        var facts = DeploymentPermitFacts.FromPreview(Diff(library), Candidate());

        facts.Workloads.Single().FromProtocolVersion.Should().BeEmpty("the previous side reads as the undeclared namespace");
        facts.Workloads.Single().ProtocolUnparseable.Should().BeTrue("an unreadable previous side fails the floor closed");
    }

    [Fact]
    public void A_workload_the_candidate_does_not_declare_has_no_floor()
    {
        var facts = DeploymentPermitFacts.FromPreview(Diff(Changed()), Candidate(Workload("other", extensions: ReeveDeploymentScenarios.Reeve("3", "2"))));

        facts.Workloads.Single().ToProtocolMinSupported.Should().BeNull();
    }

    private static void AssertBlocked(WorkloadUpdateReview review, string error)
    {
        review.Response.Should().BeEquivalentTo(WorkloadUpdateDiffResponse.Blocked(error, InstanceId, Version));
        review.Permit.Should().BeNull();
        review.Facts.Should().BeNull();
        review.MayApplyUnattended.Should().BeFalse();
    }

    private static DeploymentManifest Candidate(params WorkloadManifest[] workloads)
        => Manifest(workloads.Length == 0 ? [Workload("w")] : workloads);

    private static LibraryWorkloadDiff Changed() => new()
    {
        WorkloadId = "w",
        IsAdded = false,
        ToDigest = Digest('b'),
        SecurityChange = nameof(RequirementChangeKind.Unchanged),
        FromExtensions = ReeveDeploymentScenarios.Reeve("1", "1"),
        ToExtensions = ReeveDeploymentScenarios.Reeve("1", "1"),
        PreviousUnreadable = false,
    };

    private static LibraryWorkloadDiff Added() => Changed() with { IsAdded = true, FromExtensions = null };

    private static LibraryDiff Diff(params LibraryWorkloadDiff[] workloads) => new()
    {
        Ok = true,
        GroupInstanceId = InstanceId,
        FromVersion = "1.0.0",
        ToVersion = Version,
        Workloads = workloads,
        AddedWorkloadIds = [.. workloads.Where(w => w.IsAdded).Select(w => w.WorkloadId)],
    };

    private static DeploymentPermitDecision AutoApprove() => new()
    {
        Outcome = DeploymentPermitOutcome.AutoApprove,
        ParkReasons = [],
        InformationalNotes = [],
    };

    private static IReadOnlyList<ConsentPrivilegeItem> Items(params ConsentPrivilegeItem[] items) => items;

    private static IReadOnlyDictionary<string, IReadOnlyList<ConsentPrivilegeItem>> Privileges(
        params (string WorkloadId, IReadOnlyList<ConsentPrivilegeItem> Items)[] entries)
        => entries.ToDictionary(e => e.WorkloadId, e => e.Items, StringComparer.Ordinal);

    private void ScriptDiff(LibraryDiff diff)
        => updates.GetDiffPreviewAsync(InstanceId, Version, Arg.Any<CancellationToken>()).Returns(diff);

    private void ScriptRequirements(params (string WorkloadId, WorkloadPrivilegeRequirements Requirements)[] after)
        => requirements.ForUpdateAsync(InstanceId, Version, null, null, Arg.Any<CancellationToken>())
            .Returns(WorkloadRequirementsResult.Found(new WorkloadRequirementsRead
            {
                After = after.ToDictionary(e => e.WorkloadId, e => e.Requirements, StringComparer.Ordinal),
                Changes = new Dictionary<string, WorkloadPrivilegeRequirementsDiff>(),
                AddedWorkloadIds = [],
                RemovedWorkloadIds = [],
                Fingerprint = "fp-update",
            }));

    private void SeedRows(params WorkloadInstance[] seeded)
        => rows.ListByPluginInstanceAsync(InstanceId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(seeded));

    private static WorkloadInstance Row(string workloadId, IReadOnlyDictionary<string, string?>? parameters = null)
    {
        var row = WorkloadInstance.Create(Guid.NewGuid(), InstanceId, ModuleId, workloadId, At);
        row.SetResolvedParameters(parameters ?? new Dictionary<string, string?>(StringComparer.Ordinal), At);
        return row;
    }

    private sealed class ScriptedContributor : IDeploymentPermitContributor
    {
        public DeploymentPermitContribution Contribution { get; set; } = DeploymentPermitContribution.None;

        public List<DeploymentPermitFacts> Seen { get; } = [];

        public DeploymentPermitContribution Contribute(DeploymentPermitFacts facts)
        {
            Seen.Add(facts);
            return Contribution;
        }

        public string? DescribeRefusal(
            DeploymentPermitDecision decision, DeploymentPermitFacts facts, string? installedVersion, string candidateVersion)
            => null;
    }
}

internal static class WorkloadUpdateDiffResponseReading
{
    public static IReadOnlyList<ConsentPrivilegeItem> AddedPrivileges(this WorkloadUpdateDiffResponse response, string workloadId)
        => response.Workloads.Single(w => w.WorkloadId == workloadId).AddedPrivileges;
}
