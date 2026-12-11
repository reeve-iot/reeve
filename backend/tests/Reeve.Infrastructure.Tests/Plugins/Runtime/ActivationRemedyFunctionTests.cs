using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class ActivationRemedyFunctionTests
{
    private const string V = "2.0.0";

    private const string AfterRestartText = "alert subscribers after restart: boom";

    private const string Floor =
        "sdk_too_old: This plugin needs Reeve SDK 1.9.0 or newer in the 1.x line; this Reeve provides SDK 1.4.0.";

    private static readonly FaultSubject Reg = new FaultSubject.Registration("zwave");

    private static FaultSubject Inst() => new FaultSubject.Instance(Guid.NewGuid());

    private static ActivationCall RegResult(CallResult result) => new(CallKind.Registration, Reg, result);

    private static ActivationCall RegOk(string? version = V) => RegResult(new CallResult.Ok(version));

    private static ActivationCall Start(CallResult result) => new(CallKind.Start, Inst(), result);

    private static ActivationOutcome Ran(params ActivationCall[] calls) =>
        ActivationOutcome.Ran(V, calls, hostFailure: null, stopping: false);

    private static ActivationOutcome RanStopping(params ActivationCall[] calls) =>
        ActivationOutcome.Ran(V, calls, hostFailure: null, stopping: true);

    private static ActivationCall Reload(CallResult result) => new(CallKind.Reload, Inst(), result);

    private static (ActivationRemedy Remedy, string? Reason) Classify(
        ActivationOutcome outcome, string? partsAfterRestart = null)
    {
        var classified = ActivationRemedyFunction.Classify(outcome, partsAfterRestart);
        return (classified.Remedy, classified.Reason);
    }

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
        var outcome = Ran(RegOk(), Start(new CallResult.Failed("boom", null)));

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
    public void A_version_floor_needs_a_host_upgrade_and_carries_the_refusal()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V) { UpgradeHostCures = true })));

        remedy.Should().Be(ActivationRemedy.UpgradeHost);
        reason.Should().Be(Floor);
    }

    [Fact]
    public void A_detailed_target_framework_refusal_still_requires_a_host_upgrade()
    {
        var reason = $"target_framework_unsupported: requires .NET {Reeve.Application.Versioning.HostRuntimeVersion.Current.Major + 1}";
        var classified = Classify(Ran(RegOk(), Start(new CallResult.Failed(reason, V) { UpgradeHostCures = true })));

        classified.Remedy.Should().Be(ActivationRemedy.UpgradeHost);
        classified.Reason.Should().Be(reason);
    }

    [Fact]
    public void A_version_floor_on_a_stopping_replica_still_needs_a_host_upgrade() =>
        Classify(RanStopping(RegOk(), Start(new CallResult.Failed(Floor, V) { UpgradeHostCures = true }))).Remedy
            .Should().Be(ActivationRemedy.UpgradeHost);

    [Fact]
    public void A_refusal_that_is_not_a_floor_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("The declaration of 'zwave' differs from its build.", null)))).Remedy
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
    public void A_repeating_failure_of_a_stop_is_not_a_rejection() =>
        Classify(Ran(
                RegOk(),
                new ActivationCall(CallKind.Stop, Inst(), new CallResult.Failed("x", V) { RepeatsOnBoot = true }),
                Start(new CallResult.Failed("y", null))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_rejection_hands_out_the_call_that_was_refused_and_no_other_remedy_does()
    {
        var refused = Reload(new CallResult.Failed("declaration_mismatch: differs at factory.displayName", V) { RepeatsOnBoot = true });

        ActivationRemedyFunction.Classify(Ran(RegOk(), Start(new CallResult.Ok(V)), refused), partsAfterRestart: null)
            .Refused.Should().BeSameAs(refused);
        ActivationRemedyFunction.Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V) { UpgradeHostCures = true })), partsAfterRestart: null)
            .Refused.Should().BeNull();
        ActivationRemedyFunction.Classify(Ran(RegOk(), Start(new CallResult.Ok(V))), partsAfterRestart: null)
            .Refused.Should().BeNull();
    }

    [Fact]
    public void A_rejected_registration_on_a_stopping_replica_is_still_rejected() =>
        Classify(
                RanStopping(RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true }))).Remedy
            .Should().Be(ActivationRemedy.ReplaceArtifact);

    [Fact]
    public void A_floor_outranks_a_rejected_registration_in_either_order()
    {
        var rejected = RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true });
        var floor = Start(new CallResult.Failed(Floor, V) { UpgradeHostCures = true });

        Classify(Ran(rejected, floor)).Remedy.Should().Be(ActivationRemedy.UpgradeHost);
        Classify(Ran(floor, rejected)).Remedy.Should().Be(ActivationRemedy.UpgradeHost);
    }

    [Fact]
    public void A_succeeded_native_activation_with_parts_after_restart_needs_a_restart_naming_the_version()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Ok(V))), partsAfterRestart: AfterRestartText);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Contain(V).And.EndWith($"({AfterRestartText})");
    }

    [Fact]
    public void A_registration_alone_with_parts_after_restart_needs_a_restart() =>
        Classify(Ran(RegOk()), partsAfterRestart: AfterRestartText).Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_succeeded_activation_without_parts_after_restart_needs_no_restart() =>
        Classify(Ran(RegOk()), partsAfterRestart: null).Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void Parts_after_restart_do_not_replace_the_reason_of_a_failed_activation()
    {
        var outcome = Ran(RegOk(), Start(new CallResult.Failed("boom", null)));

        var (remedy, reason) = Classify(outcome, partsAfterRestart: AfterRestartText);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(outcome.Reason);
    }

    [Fact]
    public void A_version_floor_outranks_parts_after_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V) { UpgradeHostCures = true })), partsAfterRestart: AfterRestartText).Remedy
            .Should().Be(ActivationRemedy.UpgradeHost);

    [Fact]
    public void A_rejected_registration_outranks_parts_after_restart() =>
        Classify(
                Ran(RegResult(new CallResult.Failed("echo_mismatch", V) { RepeatsOnBoot = true })),
                partsAfterRestart: AfterRestartText).Remedy
            .Should().Be(ActivationRemedy.ReplaceArtifact);

    [Fact]
    public void An_interrupted_activation_with_parts_after_restart_keeps_its_own_reason()
    {
        var outcome = RanStopping(RegOk(), Start(new CallResult.Failed("boom", V)));

        var (remedy, reason) = Classify(outcome, partsAfterRestart: AfterRestartText);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Be(outcome.Reason);
    }

    [Fact]
    public void A_wasm_start_that_faults_in_the_versions_own_code_needs_no_remedy()
    {
        var (remedy, reason) = Classify(
            Ran(RegOk(), Start(new CallResult.Failed("describe trapped", V))));

        remedy.Should().Be(ActivationRemedy.None);
        reason.Should().BeNull();
    }

    [Fact]
    public void A_native_start_that_faults_in_the_versions_own_code_needs_no_remedy() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("describe trapped", V))))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_native_reload_that_faults_in_the_versions_own_code_needs_no_remedy() =>
        Classify(Ran(RegOk(), Reload(new CallResult.Failed("describe trapped", V))))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_reload_refused_by_the_pools_verification_is_rejected_and_never_asks_for_a_restart()
    {
        var (remedy, reason) = Classify(Ran(
            RegOk(), Reload(new CallResult.Failed("declaration_mismatch: differs at factory.displayName", V) { RepeatsOnBoot = true })));

        remedy.Should().Be(ActivationRemedy.ReplaceArtifact);
        reason.Should().Be("declaration_mismatch: differs at factory.displayName");
    }

    [Fact]
    public void A_start_refused_by_the_pools_verification_is_rejected()
    {
        var (remedy, reason) = Classify(Ran(
            RegOk(), Start(new CallResult.Failed("assembly_not_loadable: no type loads", V) { RepeatsOnBoot = true })));

        remedy.Should().Be(ActivationRemedy.ReplaceArtifact);
        reason.Should().Be("assembly_not_loadable: no type loads");
    }

    [Fact]
    public void A_floor_refusal_a_host_upgrade_does_not_cure_asks_for_no_host_upgrade()
    {
        var (remedy, _) = Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V))));

        remedy.Should().NotBe(ActivationRemedy.UpgradeHost);
    }

    [Fact]
    public void A_verification_refusal_that_a_host_upgrade_cures_still_needs_a_host_upgrade()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Reload(new CallResult.Failed(Floor, V) { RepeatsOnBoot = true, UpgradeHostCures = true })));

        remedy.Should().Be(ActivationRemedy.UpgradeHost);
        reason.Should().Be(Floor);
    }

    [Fact]
    public void A_native_start_whose_failure_carries_no_pool_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("The pool process that ran this plugin is not running.", null))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_native_start_whose_describe_overran_and_carries_no_pool_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed(
                TestPoolLaunches.ChildFailures().DescribeOverran("zwave", "default", PooledTypeVerification.DescribeBudget).Message, null))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    private const string OutsidePool = "second";

    private static CallResult.Failed WaitingForOutsidePool(string reason = "The pool 'second' that runs this plugin is not connected.") =>
        new(reason, null) { UnsettledPoolId = OutsidePool };

    [Fact]
    public void A_start_whose_describe_overran_in_a_pool_that_connects_from_outside_needs_no_restart() =>
        Classify(Ran(RegOk(), Start(WaitingForOutsidePool(
                TestPoolLaunches.ChildFailures().DescribeOverran("zwave", OutsidePool, PooledTypeVerification.DescribeBudget).Message))))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_start_that_met_no_pool_that_connects_from_outside_needs_no_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("The pool 'second' is not connected (pool_not_running).", null) { AwayPoolId = OutsidePool })))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_reload_that_met_no_pool_that_connects_from_outside_needs_no_restart() =>
        Classify(Ran(RegOk(), Reload(new CallResult.Failed("The pool 'second' is not connected (pool_not_running).", null) { AwayPoolId = OutsidePool })))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_start_whose_pool_that_connects_from_outside_ended_its_session_needs_no_restart() =>
        Classify(Ran(RegOk(), Start(WaitingForOutsidePool(
                TestPoolLaunches.ChildFailures().PoolEndedDuringVerification("zwave", OutsidePool).Message))))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_start_whose_session_ended_in_create_in_a_pool_that_connects_from_outside_needs_no_restart() =>
        Classify(Ran(RegOk(), Start(WaitingForOutsidePool(TestPoolLaunches.ChildFailures().PoolNotRunning(OutsidePool).Message))))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void One_start_that_failed_in_its_own_code_beside_one_that_waits_for_such_a_pool_needs_no_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(WaitingForOutsidePool())))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_start_that_waits_for_such_a_pool_beside_a_refused_registration_is_still_rejected()
    {
        var (remedy, reason) = Classify(Ran(
            RegResult(new CallResult.Failed("declaration_mismatch: differs at factory.displayName", V) { RepeatsOnBoot = true }),
            Start(WaitingForOutsidePool())));

        remedy.Should().Be(ActivationRemedy.ReplaceArtifact);
        reason.Should().Be("declaration_mismatch: differs at factory.displayName");
    }

    [Fact]
    public void A_start_that_waits_for_such_a_pool_beside_a_start_that_faulted_at_another_version_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("x", "1.9.0")), Start(WaitingForOutsidePool())))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_start_refused_for_a_missing_egress_proxy_section_needs_no_restart()
    {
        var refusal = PooledCallFailures.ProxyAddressMissing("zwave", OutsidePool);

        Classify(Ran(RegOk(), Start(new CallResult.Failed(refusal.Message, V))))
            .Remedy.Should().Be(ActivationRemedy.None);
    }

    [Fact]
    public void A_native_reload_whose_failure_carries_no_pool_needs_a_restart() =>
        Classify(Ran(RegOk(), Reload(new CallResult.Failed("The pool process that ran this plugin is not running.", null))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_that_faults_in_a_host_step_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("db down", null))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_that_faults_at_another_version_needs_a_restart() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("x", "1.9.0"))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_cancelled_alone_needs_a_restart_and_is_not_the_instances_fault()
    {
        var (remedy, reason) = Classify(Ran(RegOk(), Start(new CallResult.Cancelled())));

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().NotBeNull();
    }

    [Fact]
    public void A_wasm_start_fault_beside_a_cancelled_start_needs_a_restart() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Cancelled())))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_fault_beside_a_gone_start_needs_no_remedy() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Gone())))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_wasm_start_fault_beside_a_host_failure_needs_a_restart_naming_the_host_failure()
    {
        var outcome = ActivationOutcome.Ran(
            V,
            [RegOk(), Start(new CallResult.Failed("x", V))],
            "the swap bracket could not be lifted: boom",
            stopping: false);

        var (remedy, reason) = Classify(outcome);

        remedy.Should().Be(ActivationRemedy.Restart);
        reason.Should().Contain("swap bracket");
    }

    [Fact]
    public void A_wasm_start_fault_on_a_stopping_replica_needs_a_restart() =>
        Classify(RanStopping(RegOk(), Start(new CallResult.Failed("x", V))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_start_fault_after_a_registration_at_another_version_needs_a_restart() =>
        Classify(Ran(RegOk("1.9.0"), Start(new CallResult.Failed("x", V))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void A_wasm_registration_failure_at_the_version_needs_a_restart() =>
        Classify(Ran(RegResult(new CallResult.Failed("module_unreadable", V))))
            .Remedy.Should().Be(ActivationRemedy.Restart);

    [Fact]
    public void Several_wasm_start_faults_in_the_versions_own_code_need_no_remedy() =>
        Classify(
                Ran(RegOk(), Start(new CallResult.Failed("x", V)), Start(new CallResult.Failed("y", V))))
            .Remedy.Should().Be(ActivationRemedy.None);

    [Fact]
    public void A_version_floor_in_a_wasm_start_still_needs_a_host_upgrade() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed(Floor, V) { UpgradeHostCures = true })))
            .Remedy.Should().Be(ActivationRemedy.UpgradeHost);

    [Fact]
    public void A_wasm_start_fault_with_parts_after_restart_needs_no_remedy() =>
        Classify(Ran(RegOk(), Start(new CallResult.Failed("describe trapped", V))), partsAfterRestart: AfterRestartText)
            .Remedy.Should().Be(ActivationRemedy.None);
}
