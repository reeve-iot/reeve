using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;
using Rt = Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceWasmInstallJudgementTests
{
    private const string V = "2.0.0";
    private const string TypeId = "com.example.endpoint";

    private static Rt.ActivationCall Registration(Rt.CallResult result) =>
        new(Rt.CallKind.Registration, new Rt.FaultSubject.Registration(TypeId), result);

    private static Rt.ActivationCall Start(Rt.CallResult result) =>
        new(Rt.CallKind.Start, new Rt.FaultSubject.Instance(Guid.NewGuid()), result);

    private static WasmRegisterOutcome Registered(WasmPluginKind kind = WasmPluginKind.HttpEndpoint) =>
        new(true, kind, TypeId, null) { Result = new Rt.CallResult.Ok(V) };

    private static WasmRegisterOutcome Declined(string reason, bool repeatsOnBoot) =>
        new(false, WasmPluginKind.HttpEndpoint, TypeId, reason)
        {
            Result = new Rt.CallResult.Failed(reason, V) { RepeatsOnBoot = repeatsOnBoot },
        };

    private static WasmHotActivation Activation(
        Rt.ActivationCall[] calls, bool stopping = false, string? hostFailure = null) =>
        new(Registered(), Rt.ActivationOutcome.Ran(V, calls, hostFailure, stopping));

    [Fact]
    public void A_registration_ok_with_every_start_ok_needs_nothing_and_badges_nothing()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V,
            Activation([Registration(new Rt.CallResult.Ok(V)), Start(new Rt.CallResult.Ok(V))]),
            hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.None, "the committed version is live on this replica");
        AssertNoBadge(manager);
    }

    [Fact]
    public void A_trigger_registered_without_instances_needs_nothing()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var trigger = new WasmHotActivation(
            Registered(WasmPluginKind.Trigger),
            Rt.ActivationOutcome.Ran(V, [Registration(new Rt.CallResult.Ok(V))], null, false));

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId: null, V, trigger, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.None,
            "the registration put the version into the trigger registry, and a trigger has no instance to start");
        AssertNoBadge(manager);
    }

    [Fact]
    public void A_start_that_faults_in_the_versions_own_code_clears_the_badge_and_needs_nothing()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V,
            Activation([Registration(new Rt.CallResult.Ok(V)), Start(new Rt.CallResult.Failed("boom", V))]),
            hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.None,
            "a fault in the version's own code repeats on a restart, and the replica's sweep already retries the start");
        manager.Received(1).ClearRemedy(instanceId);
        AssertNoBadge(manager);
    }

    [Fact]
    public void A_start_that_faults_in_a_host_step_needs_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V,
            Activation([Registration(new Rt.CallResult.Ok(V)), Start(new Rt.CallResult.Failed("boom", null))]),
            hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.Received(1).MarkRequiresRestart(instanceId, Arg.Is<string?>(r => r != null && r.Contains("boom")));
    }

    [Fact]
    public void A_start_fault_beside_a_lift_failure_needs_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V,
            Activation(
                [Registration(new Rt.CallResult.Ok(V)), Start(new Rt.CallResult.Failed("boom", V))],
                hostFailure: "the swap bracket could not be lifted: x"),
            hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.Received(1).MarkRequiresRestart(instanceId, "the swap bracket could not be lifted: x");
    }

    [Fact]
    public void A_refusal_that_repeats_on_boot_is_rejected_and_badged_so()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        var declined = Declined("echo_mismatch", repeatsOnBoot: true);
        var activation = new WasmHotActivation(
            declined, Rt.ActivationOutcome.Ran(V, [declined.Call], null, false));

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        result.Reason.Should().Be("echo_mismatch");
        manager.Received(1).MarkArtifactRejected(instanceId, "echo_mismatch");
        manager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string?>());
        manager.DidNotReceive().MarkHostUpgradeRequired(Arg.Any<Guid>(), Arg.Any<string?>());
    }

    [Fact]
    public void A_refusal_that_does_not_repeat_needs_a_restart_badged_with_the_decline()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        var declined = Declined("module_unreadable", repeatsOnBoot: false);
        var activation = new WasmHotActivation(
            declined, Rt.ActivationOutcome.Ran(V, [declined.Call], null, false));

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart,
            "a decline a boot could repair is not a deterministic refusal");
        manager.Received(1).MarkRequiresRestart(instanceId, "module_unreadable");
        manager.DidNotReceive().MarkArtifactRejected(Arg.Any<Guid>(), Arg.Any<string?>());
    }

    [Fact]
    public void An_id_held_by_a_live_factory_needs_a_restart_not_another_artifact()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        var declined = Declined("id_held_by_non_wasm_factory", repeatsOnBoot: false);
        var activation = new WasmHotActivation(
            declined, Rt.ActivationOutcome.Ran(V, [declined.Call], null, false));

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.Received(1).MarkRequiresRestart(instanceId, "id_held_by_non_wasm_factory");
        manager.DidNotReceive().MarkArtifactRejected(Arg.Any<Guid>(), Arg.Any<string?>());
    }

    [Fact]
    public void An_install_that_needs_nothing_clears_the_instances_older_badge()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V,
            Activation([Registration(new Rt.CallResult.Ok(V)), Start(new Rt.CallResult.Ok(V))]),
            hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.Received(1).ClearRemedy(instanceId);
        AssertNoBadge(manager);
    }

    [Fact]
    public void A_kind_change_that_outranks_the_registrars_decline_badges_the_kind_change()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();
        var registration = new WasmRegisterOutcome(false, WasmPluginKind.Block, TypeId, "id_held_by_non_wasm_factory")
        {
            Result = new Rt.CallResult.Failed(Rt.TargetableTypes.KindChanged, V) { RepeatsOnBoot = true },
        };
        var activation = new WasmHotActivation(
            registration, Rt.ActivationOutcome.Ran(V, [registration.Call], null, false));

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        result.Reason.Should().Be(Rt.TargetableTypes.KindChanged);
        manager.Received(1).MarkArtifactRejected(instanceId, Rt.TargetableTypes.KindChanged);
        manager.DidNotReceive().MarkArtifactRejected(instanceId, "id_held_by_non_wasm_factory");
        manager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string?>());
    }

    [Fact]
    public void A_hot_installer_that_threw_needs_a_restart_badged_with_the_message()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation: null, hostFailure: "boom", stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.Received(1).MarkRequiresRestart(instanceId, Arg.Is<string?>(r => r != null && r.Contains("boom")));
    }

    [Fact]
    public void A_hot_installer_that_returned_nothing_needs_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation: null, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        result.Reason.Should().Be("the hot installer returned no outcome");
        manager.Received(1).MarkRequiresRestart(instanceId, "the hot installer returned no outcome");
    }

    [Fact]
    public void A_cancelled_install_on_a_stopping_replica_needs_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = Substitute.For<IPluginInstanceManager>();

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId, V, activation: null, hostFailure: "the activation was cancelled", stopping: true, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.Received(1).MarkRequiresRestart(instanceId, "the activation was cancelled");
    }

    [Fact]
    public void Without_an_instance_a_rejection_is_reported_and_badges_nothing()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var declined = Declined("echo_mismatch", repeatsOnBoot: true);
        var activation = new WasmHotActivation(
            declined, Rt.ActivationOutcome.Ran(V, [declined.Call], null, false));

        var result = PluginRepositoryService.JudgeWasmInstall(
            manager, instanceId: null, V, activation, hostFailure: null, stopping: false, NullLogger.Instance);

        result.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        result.Reason.Should().Be("echo_mismatch");
        AssertNoBadge(manager);
    }

    private static void AssertNoBadge(IPluginInstanceManager manager)
    {
        manager.DidNotReceive().MarkRequiresRestart(Arg.Any<Guid>(), Arg.Any<string?>());
        manager.DidNotReceive().MarkHostUpgradeRequired(Arg.Any<Guid>(), Arg.Any<string?>());
        manager.DidNotReceive().MarkArtifactRejected(Arg.Any<Guid>(), Arg.Any<string?>());
    }
}
