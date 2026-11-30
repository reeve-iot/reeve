using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class ActivationRemedyFunctionTests
{
    private const string V = "2.0.0";

    private const string Floor =
        "preflight_min_backend_version_fail: Manifest requires backend >= 2.39.0; running host is 2.37.1.";

    private static readonly FaultSubject Reg = new FaultSubject.Registration("zwave");

    private static readonly string[] KindNames = ["workflow blocks", "triggers", "alert subscribers"];

    private static FaultSubject Inst() => new FaultSubject.Instance(Guid.NewGuid());

    private static ActivationCall RegResult(CallResult result) => new(CallKind.Registration, Reg, result);

    private static ActivationCall RegOk(string? version = V) => RegResult(new CallResult.Ok(version));

    private static ActivationCall Start(CallResult result) => new(CallKind.Start, Inst(), result);

    private static ActivationOutcome Ran(params ActivationCall[] calls) =>
        ActivationOutcome.Ran(V, calls, hostFailure: null, stopping: false);

    private static ActivationOutcome RanStopping(params ActivationCall[] calls) =>
        ActivationOutcome.Ran(V, calls, hostFailure: null, stopping: true);

    private static (ActivationRemedy Remedy, string? Reason) Classify(
        ActivationOutcome outcome, ActivationLane lane = ActivationLane.Native, bool bootOnlyPartsPending = false,
        BootOnlyPartKinds pendingBootOnlyParts = BootOnlyPartKinds.None) =>
        ActivationRemedyFunction.Classify(outcome, lane, bootOnlyPartsPending, pendingBootOnlyParts);

    [Fact]
    public void A_succeeded_activation_needs_no_remedy()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Ok(V))));

        remedy.Should().Be(ActivationRemedy.None);
        reason.Should().BeNull();
    }

    [Fact]
    public void A_failed_start_needs_a_restart_and_carries_the_verdict_reason()
    {
        var outcome = Ran(RegOk(), Start(new CallResult.Failed("boom", V)));

        var (remedy, reason) = Classify(outcome);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(outcome.Reason);
        reason.Should().Contain("boom");
    }

    [Fact]
    public void A_registration_ok_at_another_version_needs_a_restart() =>
        Classify(Ran(RegOk("1.9.0"))).Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void An_interrupted_activation_needs_a_restart()
    {
        var outcome = RanStopping(RegOk(), Start(new CallResult.Failed("boom", V)));

        outcome.Verdict.Should().Be(ActivationVerdict.Interrupted);
        Classify(outcome).Remedy.Should().Be(ActivationRemedy.Restart);
    }

    [Fact]
    public void An_activation_that_did_not_run_needs_a_restart_and_says_why()
    {
        var (remedy, reason) = Classify(
            ActivationOutcome.NotRun(V, DidNotRunReason.Busy, "held"));

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be("held");
    }

    [Fact]
    public void An_activation_with_no_reason_still_names_one()
    {
        var (remedy, reason) = Classify(
            new ActivationOutcome(V, null, DidNotRunReason.Busy, [], null));

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be("the activation did not run");
    }

    [Fact]
    public void A_version_floor_needs_a_host_upgrade_and_carries_only_the_details()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V))));

        remedy.Should().Be(ActivationRemedy.UpgradeHost);
        reason.Should().Be("Manifest requires backend >= 2.39.0; running host is 2.37.1.");
    }

    [Fact]
    public void A_detailed_target_framework_refusal_still_requires_a_host_upgrade()
    {
        var reason = $"target_framework_unsupported: requires .NET {Reeve.Application.Versioning.HostRuntimeVersion.Current.Major + 1}";
        var classified = Classify(Ran(RegOk(), Start(new CallResult.Failed(reason, V))));

        classified.Remedy.Should().Be(ActivationRemedy.UpgradeHost);
        classified.Reason.Should().Be(reason);
    }

    [Fact]
    public void A_version_floor_on_a_stopping_replica_still_needs_a_host_upgrade() =>
        Classify(RanStopping(RegOk(), Start(new CallResult.Failed(Floor, V)))).Remedy
            .Should().Be(ActivationRemedy.UpgradeHost);

    [Fact]
    public void A_preflight_failure_that_is_not_a_floor_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("preflight_other: x", V)))).Remedy
            .Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_registration_refusal_that_repeats_on_boot_needs_another_artifact()
    {
        var (remedy, reason) = Classify(
            Ran(RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true })));

        remedy.Should().Be(ActivationRemedy.ReplaceArtifact);
        reason.Should().Be("echo_mismatch");
    }

    [Fact]
    public void A_registration_refusal_that_does_not_repeat_needs_a_restart() =>
        Classify(Ran(RegResult(new CallResult.Failed("module_unreadable", null)))).Remedy
            .Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_repeating_refusal_outside_a_registration_is_not_a_rejection() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("x", V) { RepeatsOnBoot = true })))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_rejected_registration_on_a_stopping_replica_is_still_rejected() =>
        Classify(
                RanStopping(RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true }))).Remedy
            .Should().Be(ActivationRemedy.ReplaceArtifact);

    [Fact]
    public void A_floor_outranks_a_rejected_registration_in_either_order()
    {
        var rejected = RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true });
        var floor = Start(new CallResult.Failed(Floor, V));

        Classify(Ran(rejected, floor)).Remedy.Should().Be(ActivationRemedy.UpgradeHost);
        Classify(Ran(floor, rejected)).Remedy.Should().Be(ActivationRemedy.UpgradeHost);
    }

    [Fact]
    public void A_succeeded_native_activation_with_boot_only_parts_pending_needs_a_restart_naming_them()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Ok(V))), bootOnlyPartsPending: true);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(ActivationRemedyFunction.BootOnlyPartsReason(V));
        reason.Should().Contain(V);
    }

    [Fact]
    public void A_registration_alone_with_boot_only_parts_pending_needs_a_restart() =>
        Classify(Ran(RegOk()), bootOnlyPartsPending: true).Remedy.Should().Be(ActivationRemedy.Restart);

    [Theory]
    [InlineData(BootOnlyPartKinds.WorkflowBlocks, "workflow blocks")]
    [InlineData(BootOnlyPartKinds.Triggers, "triggers")]
    [InlineData(BootOnlyPartKinds.AlertSubscribers, "alert subscribers")]
    public void The_boot_only_reason_names_each_kind_it_is_given_and_no_other(BootOnlyPartKinds kind, string name)
    {
        var (remedy, reason) = Classify(Ran(RegOk()), bootOnlyPartsPending: true, pendingBootOnlyParts: kind);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Contain(V);
        reason.Should().Contain(name);
        reason.Should().NotContainAny(KindNames.Where(other => other != name).ToArray());
    }

    [Fact]
    public void The_boot_only_reason_joins_two_kinds_with_and()
    {
        var (_, reason) = Classify(
            Ran(RegOk()), bootOnlyPartsPending: true,
            pendingBootOnlyParts: BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.AlertSubscribers);

        reason.Should().Contain("workflow blocks and alert subscribers");
    }

    [Fact]
    public void The_boot_only_reason_lists_three_kinds_in_order()
    {
        var (_, reason) = Classify(
            Ran(RegOk()), bootOnlyPartsPending: true,
            pendingBootOnlyParts: BootOnlyPartKinds.WorkflowBlocks | BootOnlyPartKinds.Triggers | BootOnlyPartKinds.AlertSubscribers);

        reason.Should().Contain("workflow blocks, triggers and alert subscribers");
    }

    [Fact]
    public void The_boot_only_reason_without_kinds_names_none_and_says_the_booted_parts_stay()
    {
        var (_, reason) = Classify(
            Ran(RegOk()), bootOnlyPartsPending: true, pendingBootOnlyParts: BootOnlyPartKinds.None);

        reason.Should().Contain(V);
        reason.Should().Contain("loaded at boot");
        reason.Should().NotContainAny(KindNames);
    }

    [Fact]
    public void The_classifiers_reason_for_pending_parts_is_the_boot_only_reason_of_those_kinds()
    {
        var (remedy, reason) = Classify(
            Ran(RegOk()), bootOnlyPartsPending: true, pendingBootOnlyParts: BootOnlyPartKinds.Triggers);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(ActivationRemedyFunction.BootOnlyPartsReason(V, BootOnlyPartKinds.Triggers));
    }

    [Fact]
    public void Boot_only_parts_pending_do_not_replace_the_reason_of_a_failed_activation()
    {
        var outcome = Ran(RegOk(), Start(new CallResult.Failed("boom", null)));

        var (remedy, reason) = Classify(outcome, bootOnlyPartsPending: true);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(outcome.Reason);
        reason.Should().NotBe(ActivationRemedyFunction.BootOnlyPartsReason(V));
    }

    [Fact]
    public void A_version_floor_outranks_pending_boot_only_parts() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V))), bootOnlyPartsPending: true).Remedy
            .Should().Be(ActivationRemedy.UpgradeHost);

    [Fact]
    public void A_rejected_registration_outranks_pending_boot_only_parts() =>
        Classify(
                Ran(RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true })),
                bootOnlyPartsPending: true).Remedy
            .Should().Be(ActivationRemedy.ReplaceArtifact);

    [Fact]
    public void An_interrupted_activation_with_boot_only_parts_pending_keeps_its_own_reason()
    {
        var outcome = RanStopping(RegOk(), Start(new CallResult.Failed("boom", V)));

        var (remedy, reason) = Classify(outcome, bootOnlyPartsPending: true);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(outcome.Reason);
    }

    [Fact]
    public void A_wasm_start_that_faults_in_the_versions_own_code_needs_no_remedy()
    {
        var (remedy, reason) = Classify(
            Ran(RegOk(), Start(new CallResult.Failed("describe trapped", V))), lane: ActivationLane.Wasm);

        remedy.Should().Be(ActivationRemedy.None);
        reason.Should().BeNull();
    }

    [Fact]
    public void A_native_start_that_faults_in_the_versions_own_code_still_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("describe trapped", V))), lane: ActivationLane.Native)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_that_faults_in_a_host_step_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("db down", null))), lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_that_faults_at_another_version_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("x", "1.9.0"))), lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_cancelled_alone_needs_a_restart_and_is_not_the_instances_fault()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Cancelled())), lane: ActivationLane.Wasm);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().NotBeNull();
    }

    [Fact]
    public void A_wasm_start_fault_beside_a_cancelled_start_needs_a_restart() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Cancelled())),
                lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_fault_beside_a_gone_start_needs_no_remedy() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Gone())),
                lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_wasm_start_fault_beside_a_host_failure_needs_a_restart_naming_the_host_failure()
    {
        var outcome = ActivationOutcome.Ran(
            V,
            [RegOk(), Start(new CallResult.Failed("x", V))],
            "the swap bracket could not be lifted: boom",
            stopping: false);

        var (remedy, reason) = Classify(outcome, lane: ActivationLane.Wasm);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Contain("swap bracket");
    }

    [Fact]
    public void A_wasm_start_fault_on_a_stopping_replica_needs_a_restart() =>
        Classify(RanStopping(RegOk(), Start(new CallResult.Failed("x", V))), lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_fault_after_a_registration_at_another_version_needs_a_restart() =>
        Classify(Ran(RegOk("1.9.0"), Start(new CallResult.Failed("x", V))), lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_registration_failure_at_the_version_needs_a_restart() =>
        Classify(Ran(RegResult(new CallResult.Failed("module_unreadable", V))), lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void Several_wasm_start_faults_in_the_versions_own_code_need_no_remedy() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Failed("y", V))),
                lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_version_floor_in_a_wasm_start_still_needs_a_host_upgrade() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V))), lane: ActivationLane.Wasm)
            .Remedy.Should().Be(ActivationRemedy.UpgradeHost);

    [Fact]
    public void A_wasm_start_fault_with_boot_only_parts_pending_needs_no_remedy() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("describe trapped", V))),
                lane: ActivationLane.Wasm,
                bootOnlyPartsPending: true)
            .Remedy.Should().Be(ActivationRemedy.None);
}
