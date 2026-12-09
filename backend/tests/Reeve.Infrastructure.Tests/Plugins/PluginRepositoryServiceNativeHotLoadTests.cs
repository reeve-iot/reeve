using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;
using Rt = Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRepositoryServiceNativeHotLoadTests
{
    private const string FloorDetail = "This plugin needs Reeve SDK 1.9.0 or newer in the 1.x line; this Reeve provides SDK 1.4.0.";
    private const string Target = "2.0.0";

    private static readonly Rt.ActivationCall Registered = Registration(new Rt.CallResult.Ok(Target));

    private static Rt.ActivationCall Registration(Rt.CallResult result) =>
        new(Rt.CallKind.Registration, new Rt.FaultSubject.Registration("com.example.native"), result);

    private static readonly Rt.CallResult PoolLost = new Rt.CallResult.Failed("The pool process that ran this plugin is not running.", null);

    private static readonly Rt.CallResult FloorRefused = new Rt.CallResult.Failed($"sdk_too_old: {FloorDetail}", Target) { UpgradeHostCures = true };

    [Fact]
    public async Task AlreadyRunning_native_instance_is_RELOADED_not_started()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        manager.ReloadedIds.Should().ContainSingle().Which.Should().Be(instanceId,
            "an already-running native instance being updated must be hot-reloaded to the new version");
        manager.StartedIds.Should().BeEmpty("the no-op StartInstanceAsync path must NOT be used for a running instance");
        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None, "a successful reload blocks nothing — the panel shows the new version");
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Native_type_update_reloads_running_sibling_and_does_not_start_disabled_target()
    {
        var runningEnabled = Guid.NewGuid();
        var disabledTarget = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { runningEnabled } };

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [runningEnabled, disabledTarget], [runningEnabled], "com.example.native", Target,
            Registered, NullLogger.Instance, CancellationToken.None);

        manager.ReloadedIds.Should().Equal(runningEnabled);
        manager.StartedIds.Should().BeEmpty();
        result.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.ClearedRemedyIds.Should().Contain(runningEnabled);
        manager.ClearedRemedyIds.Should().Contain(disabledTarget);
    }

    [Fact]
    public async Task Native_type_update_starts_enabled_sibling_that_is_not_running_here()
    {
        var enabledSibling = Guid.NewGuid();
        var disabledTarget = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [enabledSibling, disabledTarget], [enabledSibling], "com.example.native", Target,
            Registered, NullLogger.Instance, CancellationToken.None);

        manager.StartedIds.Should().ContainSingle().Which.Should().Be(enabledSibling);
        manager.ReloadedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Fresh_not_running_native_instance_is_STARTED_not_reloaded()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        manager.StartedIds.Should().ContainSingle().Which.Should().Be(instanceId,
            "a fresh (or disabled→enabled) native instance is not running yet, so it must be started");
        manager.ReloadedIds.Should().BeEmpty("a not-running instance has nothing to reload");
        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
    }

    [Fact]
    public async Task A_start_answered_by_a_restart_of_the_previous_build_is_reloaded_onto_the_update_and_blocks_nothing()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { StartResult = new Rt.CallResult.Ok("1.0.0") };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        manager.ReloadedIds.Should().Equal(instanceId);
        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Reload_after_the_pool_was_lost_marks_requires_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = PoolLost,
        };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart, "a failed reload falls back to the Requires-restart badge");
        manager.MarkedRequiresRestartIds.Should().ContainSingle().Which.Should().Be(instanceId,
            "the operator must get the Requires-restart badge when the hot-reload fails");
    }

    [Fact]
    public async Task Disabled_native_instance_is_neither_started_nor_reloaded()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: false, Target, Registered, NullLogger.Instance, CancellationToken.None);

        manager.StartedIds.Should().BeEmpty();
        manager.ReloadedIds.Should().BeEmpty();
        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
    }

    [Fact]
    public async Task A_failed_fresh_start_is_not_reported_as_ok()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { StartResult = PoolLost };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        outcome.Reason.Should().Contain("is not running");
        manager.MarkedRequiresRestartIds.Should().ContainSingle().Which.Should().Be(instanceId);
    }

    [Fact]
    public async Task An_instance_that_loaded_another_version_is_not_reported_as_ok()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId }, LoadedVersion = "1.0.0" };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        outcome.Reason.Should().Contain("1.0.0").And.Contain(Target);
        manager.RequiresRestartReasons.Should().Equal("Native plugin updated but could not be loaded without a service restart.");
    }

    [Fact]
    public async Task A_failed_registration_is_not_reported_as_ok_even_when_the_instance_loaded()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registration(new Rt.CallResult.Failed("signature_rejected", Target)), NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        outcome.Reason.Should().Contain("signature_rejected");
    }

    [Fact]
    public async Task A_disabled_instance_with_a_failed_registration_is_badged_requires_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: false, Target, Registration(new Rt.CallResult.Failed("no_plugin_factory", Target)), NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.MarkedRequiresRestartIds.Should().ContainSingle().Which.Should().Be(instanceId);
        manager.RequiresRestartReasons.Should().Equal(
            "Native plugin updated, but its type could not be registered without a service restart.");
    }

    [Fact]
    public async Task A_registration_refusal_that_repeats_on_boot_is_rejected_not_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target,
            Registration(new Rt.CallResult.Failed("plugin_type_id_mismatch", Target) { RepeatsOnBoot = true }),
            NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        outcome.Reason.Should().Be("plugin_type_id_mismatch");
        manager.MarkedArtifactRejectedIds.Should().ContainSingle().Which.Should().Be(instanceId);
        manager.ArtifactRejectedReasons.Should().Equal("plugin_type_id_mismatch");
        manager.MarkedRequiresRestartIds.Should().BeEmpty("a restart re-runs the same registration refusal");
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_rejected_registration_badges_a_disabled_instance_too()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: false, Target,
            Registration(new Rt.CallResult.Failed("plugin_type_id_mismatch", Target) { RepeatsOnBoot = true }),
            NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        manager.MarkedArtifactRejectedIds.Should().ContainSingle().Which.Should().Be(instanceId);
        manager.ArtifactRejectedReasons.Should().Equal("plugin_type_id_mismatch");
        manager.StartedIds.Should().BeEmpty();
        manager.ReloadedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_install_that_needs_nothing_clears_an_enabled_instances_older_badge()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.ClearedRemedyIds.Should().Equal(instanceId);
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        manager.MarkedArtifactRejectedIds.Should().BeEmpty();
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_install_that_needs_nothing_clears_a_disabled_instances_older_badge()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: false, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.ClearedRemedyIds.Should().Equal(instanceId);
        manager.StartedIds.Should().BeEmpty();
        manager.ReloadedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_an_instance_a_registered_type_needs_nothing()
    {
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId: null, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.StartedIds.Should().BeEmpty("there is no instance to load");
        manager.ReloadedIds.Should().BeEmpty();
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
        manager.MarkedArtifactRejectedIds.Should().BeEmpty();
        manager.ClearedRemedyIds.Should().BeEmpty("there is no instance whose badge this install could retire");
    }

    [Fact]
    public async Task Without_an_instance_a_rejected_registration_is_reported_and_badges_nothing()
    {
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId: null, isEnabled: true, Target,
            Registration(new Rt.CallResult.Failed("echo_mismatch", Target) { RepeatsOnBoot = true }),
            NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        outcome.Reason.Should().Be("echo_mismatch");
        manager.MarkedArtifactRejectedIds.Should().BeEmpty("no instance exists to carry the badge");
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_an_instance_a_registration_only_type_needs_a_restart()
    {
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId: null, isEnabled: true, Target, Registration(new Rt.CallResult.NotApplicable()),
            NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_an_instance_no_registration_result_needs_a_restart()
    {
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId: null, isEnabled: true, Target, registration: null, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        outcome.Reason.Should().Be($"no registration at {Target}");
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
    }

    private static readonly Rt.AlertSubscriberSwapOutcome SubscribersAfterRestart =
        Rt.AlertSubscriberSwapOutcome.AfterRestart(Target, "`Notify` could not be built: boom");

    private static Task<NativeActivationTail> AfterRestartTail(IReadOnlyList<Rt.ActivationCall> loads) =>
        Task.FromResult(new NativeActivationTail(Registered, AlertSubscribers: SubscribersAfterRestart));

    [Fact]
    public async Task A_reloaded_instance_whose_alert_subscribers_answered_after_restart_needs_a_restart_naming_them()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [instanceId], "com.example.native", Target, Registered, NullLogger.Instance,
            CancellationToken.None, afterLoads: AfterRestartTail);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.ReloadedIds.Should().Equal(instanceId);
        manager.MarkedRequiresRestartIds.Should().Equal(instanceId);
        manager.RequiresRestartReasons.Should().ContainSingle().Which.Should().Contain("alert subscribers after restart").And.Contain("boom");
        outcome.ReloadFailed.Should().BeFalse("the reload itself came back Ok");
    }

    [Fact]
    public async Task A_disabled_instance_whose_alert_subscribers_answered_after_restart_is_badged_requires_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [], "com.example.native", Target, Registered, NullLogger.Instance,
            CancellationToken.None, afterLoads: AfterRestartTail);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.MarkedRequiresRestartIds.Should().Equal(instanceId);
        manager.RequiresRestartReasons.Should().ContainSingle().Which.Should().Contain("alert subscribers after restart");
        manager.StartedIds.Should().BeEmpty();
        manager.ReloadedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_an_instance_alert_subscribers_answered_after_restart_need_a_restart_and_badge_nothing()
    {
        var manager = new RecordingInstanceManager();

        var outcome = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [], [], "com.example.native", Target, Registered, NullLogger.Instance,
            CancellationToken.None, afterLoads: AfterRestartTail);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.MarkedRequiresRestartIds.Should().BeEmpty("no instance exists to carry the badge");
        manager.ClearedRemedyIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Parts_that_answered_after_restart_do_not_replace_a_failed_loads_badge_text()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { StartResult = PoolLost };

        var outcome = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [instanceId], "com.example.native", Target, Registered, NullLogger.Instance,
            CancellationToken.None, afterLoads: AfterRestartTail);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.RequiresRestartReasons.Should().Equal(
            "Native plugin updated but could not be loaded without a service restart.");
    }

    [Fact]
    public async Task In_safe_mode_alert_subscribers_that_answered_after_restart_still_need_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [instanceId], "com.example.native", Target, Registered, NullLogger.Instance,
            CancellationToken.None, inSafeMode: true, afterLoads: AfterRestartTail);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.StartedIds.Should().BeEmpty();
        manager.ReloadedIds.Should().BeEmpty();
        manager.MarkedRequiresRestartIds.Should().Equal(instanceId);
    }

    [Theory]
    [InlineData(Rt.ActivationRemedy.None, false, false, false)]
    [InlineData(Rt.ActivationRemedy.Restart, true, false, false)]
    [InlineData(Rt.ActivationRemedy.UpgradeHost, false, true, false)]
    [InlineData(Rt.ActivationRemedy.ReplaceArtifact, false, false, true)]
    public void The_response_carries_exactly_one_blocked_outcome(
        Rt.ActivationRemedy remedy, bool requiresRestart, bool hostUpgrade, bool rejected)
    {
        var fields = PluginRepositoryService.ResponseFields(new NativeHotLoadResult(remedy, "the reason"));

        fields.RequiresRestart.Should().Be(requiresRestart);
        fields.HostUpgradeReason.Should().Be(hostUpgrade ? "the reason" : null, "the reason travels with its own field");
        fields.ArtifactRejectedReason.Should().Be(rejected ? "the reason" : null);
    }

    [Theory]
    [InlineData(Rt.ActivationRemedy.None, null)]
    [InlineData(Rt.ActivationRemedy.Restart, "restart")]
    [InlineData(Rt.ActivationRemedy.UpgradeHost, "host upgrade")]
    [InlineData(Rt.ActivationRemedy.ReplaceArtifact, "rejected artifact")]
    public void MarkRemedy_writes_only_the_badge_of_its_remedy(Rt.ActivationRemedy remedy, string? expectedBadge)
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager();

        PluginRepositoryService.MarkRemedy(manager, instanceId, remedy, "the reason");

        var expectedClears = remedy == Rt.ActivationRemedy.None
            ? new List<Guid> { instanceId }
            : new List<Guid>();
        manager.ClearedRemedyIds.Should().Equal(expectedClears);
        AssertBadge(manager.MarkedRequiresRestartIds, manager.RequiresRestartReasons, "restart");
        AssertBadge(manager.MarkedHostUpgradeIds, manager.HostUpgradeReasons, "host upgrade");
        AssertBadge(manager.MarkedArtifactRejectedIds, manager.ArtifactRejectedReasons, "rejected artifact");

        void AssertBadge(List<Guid> ids, List<string?> reasons, string badge)
        {
            if (expectedBadge == badge)
            {
                ids.Should().Equal(instanceId);
                reasons.Should().Equal("the reason");
                return;
            }

            ids.Should().BeEmpty();
            reasons.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task In_safe_mode_a_hot_load_starts_and_reloads_nothing_and_a_registration_at_the_target_succeeds()
    {
        var running = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { running } };

        var reloaded = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, running, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None, inSafeMode: true);
        var started = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, fresh, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None, inSafeMode: true);

        manager.ReloadedIds.Should().BeEmpty();
        manager.StartedIds.Should().BeEmpty();
        reloaded.Remedy.Should().Be(Rt.ActivationRemedy.None);
        started.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        reloaded.ReloadFailed.Should().BeFalse("a skipped reload did not run");
    }

    [Fact]
    public async Task In_safe_mode_a_failed_registration_badges_the_type_not_the_skipped_load()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registration(new Rt.CallResult.Failed("no_plugin_factory", Target)),
            NullLogger.Instance, CancellationToken.None, inSafeMode: true);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.RequiresRestartReasons.Should().Equal(
            "Native plugin updated, but its type could not be registered without a service restart.");
    }

    [Fact]
    public async Task A_failed_type_registration_is_not_a_failed_reload_and_its_badge_says_so()
    {
        var instanceId = Guid.NewGuid();
        var registered = new RecordingInstanceManager { RunningIds = { instanceId } };
        var threw = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadThrows = new InvalidOperationException("locked"),
        };
        var typeFailed = Registration(new Rt.CallResult.Failed("no_plugin_factory", Target));

        var typeOnly = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            registered, instanceId, isEnabled: true, Target, typeFailed, NullLogger.Instance, CancellationToken.None);
        var both = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            threw, instanceId, isEnabled: true, Target, typeFailed, NullLogger.Instance, CancellationToken.None);

        typeOnly.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        typeOnly.ReloadFailed.Should().BeFalse();
        registered.RequiresRestartReasons.Should().Equal(
            "Native plugin updated, but its type could not be registered without a service restart.");
        both.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        both.ReloadFailed.Should().BeTrue();
        threw.RequiresRestartReasons.Should().Equal("Native plugin updated but could not be loaded without a service restart.");
    }

    [Fact]
    public async Task A_cancelled_registration_or_load_asks_for_a_restart_and_names_what_was_cancelled()
    {
        var instanceId = Guid.NewGuid();
        var loaded = new RecordingInstanceManager { RunningIds = { instanceId } };
        var cancelledLoad = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Reeve.Infrastructure.Plugins.Runtime.CallResult.Cancelled(),
        };

        var registration = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            loaded, instanceId, isEnabled: true, Target, Registration(new Rt.CallResult.Cancelled()), NullLogger.Instance, CancellationToken.None);
        var load = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            cancelledLoad, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        registration.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        registration.Reason.Should().Be("Registration of com.example.native was cancelled");
        load.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        load.Reason.Should().Be($"Reload of instance {instanceId} was cancelled");
    }

    [Fact]
    public async Task No_registration_result_is_not_reported_as_ok()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, registration: null, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart, "with no registration ok at the target the verdict fails");
        outcome.Reason.Should().Be($"no registration at {Target}");
    }

    [Fact]
    public async Task After_stopping_a_skipped_load_interrupts_the_install_instead_of_succeeding()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None,
            inSafeMode: true, stopping: true);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart, "after stopping, a result other than ok is a refusal");
    }

    [Fact]
    public async Task Only_a_reload_that_ran_and_did_not_come_back_ok_is_a_failed_reload()
    {
        async Task<bool> ReloadFailed(RecordingInstanceManager manager, Guid id, bool inSafeMode = false) =>
            (await PluginRepositoryService.HotLoadNativeInstanceAsync(
                manager, id, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None, inSafeMode)).ReloadFailed;
        var id = Guid.NewGuid();

        (await ReloadFailed(new RecordingInstanceManager { RunningIds = { id }, ReloadThrows = new InvalidOperationException("x") }, id))
            .Should().BeTrue();
        (await ReloadFailed(new RecordingInstanceManager { RunningIds = { id }, ReloadResult = FloorRefused }, id)).Should().BeTrue();
        (await ReloadFailed(new RecordingInstanceManager { RunningIds = { id }, LoadedVersion = "1.0.0" }, id))
            .Should().BeFalse("a reload that came back Ok did not fail");
        (await ReloadFailed(new RecordingInstanceManager { RunningIds = { id } }, id, inSafeMode: true)).Should().BeFalse();
        (await ReloadFailed(new RecordingInstanceManager { StartThrows = new InvalidOperationException("x") }, id)).Should().BeFalse();
        (await ReloadFailed(new RecordingInstanceManager { StartResult = FloorRefused }, id)).Should().BeFalse();
    }

    [Fact]
    public async Task A_reload_refused_before_its_stop_logs_that_the_old_copy_keeps_running()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed("refused for the address", Target) { IsRefusal = true },
        };
        var logger = new LineLogger();

        await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, logger, CancellationToken.None);

        var line = logger.Lines.Should().ContainSingle().Subject;
        line.Should().StartWith(
            $"Plugin install: native plugin at {Target} is registered; instance {instanceId} kept running the previous version "
            + "because its reload was refused (");
        line.Should().Contain("refused for the address");
        line.Should().EndWith("); the refusal is recorded at that version.");
    }

    [Fact]
    public async Task A_reload_that_failed_in_the_versions_own_code_logs_the_health_and_the_retry()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed("boom", Target),
        };
        var logger = new LineLogger();

        await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, logger, CancellationToken.None);

        var line = logger.Lines.Should().ContainSingle().Subject;
        line.Should().StartWith(
            $"Plugin install: native plugin at {Target} is registered; instance {instanceId} failed in that version's own code (");
        line.Should().EndWith("). Its health shows the fault, and the replica retries the start.");
    }

    [Fact]
    public async Task A_version_floor_refusal_does_not_ask_for_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = FloorRefused,
        };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.UpgradeHost);
        manager.MarkedRequiresRestartIds.Should().BeEmpty(
            "restarting re-runs the same version comparison, so promising it helps is a lie");
    }

    [Fact]
    public void A_target_framework_refusal_maps_to_host_upgrade()
    {
        var outcome = Rt.ActivationOutcome.Ran(
            Target,
            [Registration(new Rt.CallResult.Failed("target_framework_unsupported", Target) { UpgradeHostCures = true })],
            hostFailure: null,
            stopping: false);

        Rt.ActivationRemedyFunction.Classify(outcome, partsAfterRestart: null)
            .Remedy.Should().Be(Rt.ActivationRemedy.UpgradeHost);
    }

    [Fact]
    public async Task A_version_floor_refusal_carries_the_floor_and_the_host_it_was_measured_against()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = FloorRefused,
        };

        var result = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        manager.MarkedHostUpgradeIds.Should().ContainSingle().Which.Should().Be(instanceId);
        manager.HostUpgradeReasons.Should().ContainSingle()
            .Which.Should().Contain("1.9.0").And.Contain("1.4.0");
        result.Reason.Should().Contain("1.9.0").And.Contain("1.4.0");
    }

    [Fact]
    public async Task A_refused_reload_that_is_not_a_version_floor_is_rejected_not_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed("The declaration of 'com.example.native' differs from its build.", Target)
            {
                RepeatsOnBoot = true,
            },
        };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_the_pool_refuses_answers_rejected_and_leaves_the_old_copy_running()
    {
        var instanceId = Guid.NewGuid();
        const string refusal = "declaration_mismatch: The plugin 'com.example.native' 2.0.0 does not match its manifest at factory.displayName.";
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed(refusal, Target) { RepeatsOnBoot = true },
        };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.ReplaceArtifact);
        outcome.Reason.Should().Be(refusal);
        outcome.ReloadFailed.Should().BeTrue();
        manager.MarkedArtifactRejectedIds.Should().Equal(instanceId);
        manager.ArtifactRejectedReasons.Should().Equal(refusal);
        manager.MarkedRequiresRestartIds.Should().BeEmpty("a restart repeats the refusal");
        manager.IsInstanceRunning(instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task An_update_that_met_no_pool_still_asks_for_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId }, ReloadResult = PoolLost };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        manager.MarkedRequiresRestartIds.Should().Equal(instanceId);
        manager.MarkedArtifactRejectedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task An_update_whose_instance_waits_for_a_pool_that_connects_from_outside_marks_no_badge()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed("The plugin type 'com.example.native' could not be verified: the pool 'second' did not describe it within 30 s.", null)
            {
                UnsettledPoolId = "second",
            },
        };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        manager.MarkedArtifactRejectedIds.Should().BeEmpty();
        manager.MarkedHostUpgradeIds.Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_met_a_lost_pool_logs_the_pool_and_not_the_versions_own_code()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed("The pool 'second' is not connected.", null) { AwayPoolId = "second" },
        };
        var logger = new LineLogger();

        await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, logger, CancellationToken.None);

        var line = logger.Lines.Should().ContainSingle().Subject;
        line.Should().StartWith(
            $"Plugin install: native plugin at {Target} is registered; instance {instanceId} did not start in the pool 'second', "
            + "which connects from outside (");
        line.Should().Contain("is not connected");
        line.Should().EndWith("); its health shows the fault, and the replica retries the start.");
        line.Should().NotContain("own code");
    }

    [Fact]
    public async Task A_start_whose_verdict_in_a_pool_is_unsettled_logs_the_pool_and_not_the_versions_own_code()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = new Rt.CallResult.Failed("The pool 'second' did not describe the type within 30 s.", null)
            {
                UnsettledPoolId = "second",
            },
        };
        var logger = new LineLogger();

        await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, logger, CancellationToken.None);

        var line = logger.Lines.Should().ContainSingle().Subject;
        line.Should().StartWith(
            $"Plugin install: native plugin at {Target} is registered; instance {instanceId} did not start in the pool 'second', "
            + "which connects from outside (");
        line.Should().Contain("did not describe the type");
        line.Should().EndWith("); its health shows the fault, and the replica retries the start.");
        line.Should().NotContain("own code");
    }

    [Fact]
    public async Task An_update_whose_new_copy_faults_in_its_own_code_asks_for_nothing_and_leaves_the_fault_to_the_instances_health()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadThrows = new InvalidOperationException("device unreachable"),
        };

        var outcome = await PluginRepositoryService.HotLoadNativeInstanceAsync(
            manager, instanceId, isEnabled: true, Target, Registered, NullLogger.Instance, CancellationToken.None);

        outcome.Remedy.Should().Be(Rt.ActivationRemedy.None);
        outcome.ReloadFailed.Should().BeTrue();
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
        manager.MarkedArtifactRejectedIds.Should().BeEmpty();
    }

    [Fact]
    public async Task The_install_door_swaps_equal_blocks_after_the_reloads_and_needs_no_restart_for_them()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };
        var (registry, booted, registration) = PreparedBlocks(TestBlockFactory.Int(SwapBlock, "Count"));
        var reloadsBeforeWrite = -1;

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [instanceId], "com.example.native", Target, registration.Call, NullLogger.Instance,
            CancellationToken.None,
            afterLoads: loads =>
            {
                reloadsBeforeWrite = manager.ReloadedIds.Count;
                return NativeActivationTail.AfterAsync(registration, loads, CancellationToken.None);
            });

        reloadsBeforeWrite.Should().Be(1);
        registry.Find(SwapBlock).Should().NotBeSameAs(booted);
        result.Remedy.Should().Be(Rt.ActivationRemedy.None);
        manager.MarkedRequiresRestartIds.Should().BeEmpty();
    }

    [Fact]
    public async Task The_install_door_writes_no_blocks_when_a_reload_failed()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager
        {
            RunningIds = { instanceId },
            ReloadResult = PoolLost,
        };
        var (registry, booted, registration) = PreparedBlocks(TestBlockFactory.Int(SwapBlock, "Count"));

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [instanceId], "com.example.native", Target, registration.Call, NullLogger.Instance,
            CancellationToken.None,
            afterLoads: loads => NativeActivationTail.AfterAsync(registration, loads, CancellationToken.None));

        registry.Find(SwapBlock).Should().BeSameAs(booted);
        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
    }

    [Fact]
    public async Task A_succeeded_activation_whose_alert_subscribers_answered_after_restart_needs_a_restart()
    {
        var instanceId = Guid.NewGuid();
        var manager = new RecordingInstanceManager { RunningIds = { instanceId } };
        var slots = new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots
        {
            Answer = new Reeve.Infrastructure.Plugins.Repairs.AlertSubscriberReplacement(
                Reeve.Infrastructure.Plugins.Repairs.AlertSubscriberReplacementResult.Failed, "`Notify` could not be built: boom"),
        };
        var ledger = new Rt.NativeBootLedger();
        ledger.RecordPartsLoaded("com.example.native", Rt.PluginPartKinds.AlertSubscribers, "1.0.0");
        IReadOnlyList<PluginAlertSubscriberType> subscribers =
            [new PluginAlertSubscriberType(typeof(object), "com.example.native", PluginManifestPermissions.Empty)];
        var registration = new NativeRegisterOutcome(true, "com.example.native", null)
        {
            Result = new Rt.CallResult.Ok(Target),
            AlertSubscribers = NativeAlertSubscriberSwap.Prepare(
                "com.example.native", Target, subscribers, slots, ledger,
                Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), NullLogger.Instance),
        };

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [instanceId], [instanceId], "com.example.native", Target, registration.Call, NullLogger.Instance,
            CancellationToken.None,
            afterLoads: loads => NativeActivationTail.AfterAsync(registration, loads, CancellationToken.None));

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        result.ReloadFailed.Should().BeFalse();
        manager.MarkedRequiresRestartIds.Should().Equal(instanceId);
        manager.RequiresRestartReasons.Should().ContainSingle().Which.Should().Contain("alert subscribers after restart").And.Contain("boom");
    }

    [Fact]
    public async Task The_install_door_needs_no_restart_for_a_pooled_plugin_whose_only_parts_are_triggers()
    {
        var manager = new RecordingInstanceManager();
        var (registry, registration) = PreparedPooledTrigger(new Rt.CallResult.NotApplicable());

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [], [], "com.example.native", Target, registration.Call, NullLogger.Instance,
            CancellationToken.None,
            afterLoads: loads => NativeActivationTail.AfterAsync(registration, loads, CancellationToken.None));

        result.Remedy.Should().Be(Rt.ActivationRemedy.None);
        registry.OwnedBy("com.example.native").Should().Equal(PooledTriggerTypeId);
    }

    [Fact]
    public async Task The_install_door_still_asks_for_a_restart_when_the_trigger_swap_of_a_pooled_plugin_fell_short()
    {
        var manager = new RecordingInstanceManager();
        var (registry, registration) = PreparedPooledTrigger(new Rt.CallResult.Ok("1.0.0"));

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [], [], "com.example.native", Target, registration.Call, NullLogger.Instance,
            CancellationToken.None,
            afterLoads: loads => NativeActivationTail.AfterAsync(registration, loads, CancellationToken.None));

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        registry.OwnedBy("com.example.native").Should().BeEmpty();
    }

    [Fact]
    public async Task The_install_door_still_asks_for_a_restart_when_the_trigger_swap_of_a_pooled_plugin_was_superseded()
    {
        var manager = new RecordingInstanceManager();
        var (registry, registration) = PreparedPooledTrigger(new Rt.CallResult.NotApplicable());

        var result = await PluginRepositoryService.HotLoadNativeInstancesAsync(
            manager, [], [], "com.example.native", Target, registration.Call, NullLogger.Instance,
            CancellationToken.None,
            afterLoads: async loads =>
            {
                var completed = await registration.AfterInstanceCallsAsync([registration.Call, .. loads], _ => false);
                return new NativeActivationTail(
                    completed.Call, completed.BlocksOutcome, completed.AlertSubscribersOutcome);
            });

        result.Remedy.Should().Be(Rt.ActivationRemedy.Restart);
        registry.OwnedBy("com.example.native").Should().BeEmpty();
    }

    private const string PooledTriggerTypeId = "com.example.native.described-trigger";

    private static (Reeve.Infrastructure.Automations.TriggerPluginRegistry Registry, NativeRegisterOutcome Registration)
        PreparedPooledTrigger(Rt.CallResult result)
    {
        var owner = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsOwner(
            "com.example.native", "/plugins/Native.dll", Target, PluginManifestPermissions.Empty,
            Pools.Pooled.PooledPartsRig.NoParts);
        var factory = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTriggerFactory(
            owner, Pools.Pooled.PooledTriggerFactoryTests.Descriptor(PooledTriggerTypeId), Pools.Pooled.InertTriggerServices.Create());
        var registry = new Reeve.Infrastructure.Automations.TriggerPluginRegistry([], []);
        var swap = new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledTriggerSwap(
            "com.example.native", Target, [factory], registry,
            new Reeve.Infrastructure.Automations.AutomationTriggerReloader(), NullLogger.Instance);
        return (registry, new NativeRegisterOutcome(false, "com.example.native", "no_plugin_factory")
        {
            Instanceless = true,
            Result = result,
            Triggers = swap,
        });
    }

    private const string SwapBlock = "com.example.block";

    private static (Reeve.Infrastructure.Automations.WorkflowBlockRegistry Registry, ReeveWorkflow.Abstractions.IWorkflowBlockFactory Booted, NativeRegisterOutcome Registration)
        PreparedBlocks(ReeveWorkflow.Abstractions.IWorkflowBlockFactory incoming)
    {
        var registry = new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []);
        var booted = TestBlockFactory.Int(SwapBlock, "Count");
        registry.ReplaceOwnedBlocks("com.example.native", [booted]);
        var ledger = new Rt.NativeBootLedger();
        ledger.RecordPartsLoaded("com.example.native", Rt.PluginPartKinds.WorkflowBlocks, "1.0.0");
        var swap = new NativeBlockSwap(
            "com.example.native", Target, [incoming], registry, ledger,
            Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), NullLogger.Instance);
        return (registry, booted, new NativeRegisterOutcome(true, "com.example.native", null)
        {
            Result = new Rt.CallResult.Ok(Target),
            Blocks = swap,
        });
    }

    private sealed class LineLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private sealed class RecordingInstanceManager : IPluginInstanceManager
    {
        public IDeviceEventSink? GetDeviceEventSink(Guid instanceId) => null;
        public HashSet<Guid> RunningIds { get; } = new();
        public List<Guid> StartedIds { get; } = new();
        public List<Guid> ReloadedIds { get; } = new();
        public List<Guid> MarkedRequiresRestartIds { get; } = new();
        public List<Guid> MarkedHostUpgradeIds { get; } = new();
        public List<string?> HostUpgradeReasons { get; } = new();
        public List<Guid> MarkedArtifactRejectedIds { get; } = new();
        public List<string?> ArtifactRejectedReasons { get; } = new();
        public Exception? ReloadThrows { get; set; }
        public Reeve.Infrastructure.Plugins.Runtime.CallResult? ReloadResult { get; set; }
        public Exception? StartThrows { get; set; }
        public string? LoadedVersion { get; set; } = Target;

        public bool IsInstanceRunning(Guid instanceId) => RunningIds.Contains(instanceId);

        public Task StartInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            StartedIds.Add(instanceId);
            if (StartThrows is not null) throw StartThrows;
            return Task.CompletedTask;
        }

        public Reeve.Infrastructure.Plugins.Runtime.CallResult? StartResult { get; set; }

        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> StartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            StartedIds.Add(instanceId);
            return Task.FromResult(StartResult ?? ResultOf(StartThrows));
        }

        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> StopInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> ReloadPluginInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            ReloadedIds.Add(instanceId);
            return Task.FromResult(ReloadResult ?? ResultOf(ReloadThrows));
        }

        private Reeve.Infrastructure.Plugins.Runtime.CallResult ResultOf(Exception? failure) => failure switch
        {
            null => new Reeve.Infrastructure.Plugins.Runtime.CallResult.Ok(LoadedVersion),
            _ => new Reeve.Infrastructure.Plugins.Runtime.CallResult.Failed(failure.Message, Target),
        };

        public Task ReloadPluginInstanceAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            ReloadedIds.Add(instanceId);
            if (ReloadThrows is not null) throw ReloadThrows;
            return Task.CompletedTask;
        }

        public List<string?> RequiresRestartReasons { get; } = [];

        public void MarkRequiresRestart(Guid instanceId, string? reason)
        {
            MarkedRequiresRestartIds.Add(instanceId);
            RequiresRestartReasons.Add(reason);
        }

        public void MarkHostUpgradeRequired(Guid instanceId, string? reason)
        {
            MarkedHostUpgradeIds.Add(instanceId);
            HostUpgradeReasons.Add(reason);
        }

        public void MarkArtifactRejected(Guid instanceId, string? reason)
        {
            MarkedArtifactRejectedIds.Add(instanceId);
            ArtifactRejectedReasons.Add(reason);
        }

        public List<Guid> ClearedRemedyIds { get; } = [];

        public void ClearRemedy(Guid instanceId) => ClearedRemedyIds.Add(instanceId);

        public Task StopInstanceAsync(Guid instanceId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RestartInstanceAsync(Guid instanceId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<Reeve.Infrastructure.Plugins.Runtime.CallResult> RestartInstanceWithResultAsync(Guid instanceId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<IAsyncDisposable> BeginSwapAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken)
            => ValueTask.FromResult<IAsyncDisposable>(NoPluginReloadGuard.Nothing);
        public IInputPlugin? GetInputPlugin(Guid instanceId) => null;
        public IOutputPlugin? GetOutputPlugin(Guid instanceId) => null;
        public IReadOnlyCollection<(Guid InstanceId, IOutputPlugin Plugin)> GetOutputPlugins() => Array.Empty<(Guid, IOutputPlugin)>();
        public IReadOnlyCollection<(Guid InstanceId, string PluginTypeId, IPeerCallHandler Handler)> GetPeerCallableInstances() => Array.Empty<(Guid, string, IPeerCallHandler)>();
        public IReadOnlyCollection<IDiscoveryProvider> GetDiscoveryProviders() => Array.Empty<IDiscoveryProvider>();
        public PluginHealthReport GetHealth(Guid instanceId) => new(PluginHealthStatus.Unknown, null, DateTimeOffset.UtcNow);
        public PluginRuntimeHealthSnapshot GetHealthSnapshot(Guid instanceId) => new(PluginHealthStatus.Unknown, null, null, 0, null, null, null);
        public string? GetPluginTypeId(Guid instanceId) => null;
        public Task<string?> GetPluginTypeIdAsync(Guid instanceId, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public IReadOnlyCollection<Guid> GetRunningInstanceIds(string pluginTypeId) => RunningIds;
        public Task StopAllAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public string? GetLoadedAssemblySha(string assemblyPath) => null;
        public IEnumerable<string> GetLoadedAssemblyPaths() => Array.Empty<string>();
        public string? GetRequiresRestart(Guid instanceId) => null;
        public string? GetHostUpgradeRequired(Guid instanceId) => null;
        public string? GetArtifactRejected(Guid instanceId) => null;
        public IReevePlugin? GetPlugin(Guid instanceId) => null;
        public PluginIncarnation? GetPluginIncarnation(Guid instanceId) => null;
        public Reeve.PluginAbstractions.Repairs.IRepairFlowFactory? GetRepairFlowFactory(Guid instanceId) => null;
        public IHttpEndpointPlugin? GetRunningEndpointPlugin(string pluginTypeId) => null;
    }
}
