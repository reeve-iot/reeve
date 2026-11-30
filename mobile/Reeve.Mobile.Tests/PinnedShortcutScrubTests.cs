using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class PinnedShortcutScrubTests
{
    private const string Neutral = SessionSurfaceCoordinator.SignedOutMessage;

    [Fact]
    public void Disable_relabels_every_pinned_copy_before_it_disables_it()
    {
        var launcher = new FakeLauncher().Pin("a", "Bedroom heater").Pin("b", "Hallway light");

        PinnedShortcutScrub.Disable(launcher, Neutral);

        launcher.Calls.Should().Equal("relabel", "disable");
        launcher.RelabelCalls.Single().Ids.Should().Equal("a", "b");
        launcher.RelabelCalls.Single().Message.Should().Be(Neutral);
        launcher.DisableCalls.Single().Ids.Should().Equal("a", "b");
        launcher.DisableCalls.Single().Message.Should().Be(Neutral);
        launcher.Labels.Should().NotBeEmpty().And.AllSatisfy(label => label.Should().Be(Neutral));
    }

    [Fact]
    public void Disable_still_disables_when_the_launcher_refuses_the_relabel()
    {
        var launcher = new FakeLauncher { RelabelSucceeds = false }.Pin("a", "Bedroom heater");

        PinnedShortcutScrub.Disable(launcher, Neutral);

        launcher.DisableCalls.Single().Ids.Should().Equal("a");
        launcher.Labels.Should().Equal(
            ["Bedroom heater"],
            "a refused relabel leaves the launcher label untouched");
    }

    [Fact]
    public void Disable_still_disables_when_the_relabel_throws()
    {
        var launcher = new FakeLauncher { RelabelThrows = new InvalidOperationException("dead binder") }
            .Pin("a", "Bedroom heater");

        var act = () => PinnedShortcutScrub.Disable(launcher, Neutral);

        act.Should().NotThrow();
        launcher.DisableCalls.Single().Ids.Should().Equal("a");
    }

    [Fact]
    public void Disable_records_the_residual_when_the_relabel_is_refused()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher { RelabelSucceeds = false }.Pin("a", "Bedroom heater");

        PinnedShortcutScrub.Disable(launcher, Neutral, log.Add);

        log.Should().ContainSingle(line => line.Contains("could not be relabelled", StringComparison.Ordinal));
    }

    [Fact]
    public void Disable_touches_nothing_when_no_copies_are_pinned()
    {
        var launcher = new FakeLauncher();

        PinnedShortcutScrub.Disable(launcher, Neutral);

        launcher.Calls.Should().BeEmpty();
    }

    [Fact]
    public void Enable_re_enables_the_copies_the_scrub_neutralised()
    {
        var launcher = new FakeLauncher()
            .Pin("a", Neutral, enabled: false)
            .Pin("b", Neutral, enabled: false);

        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.EnableCalls.Single().Should().Equal("a", "b");
        launcher.RelabelCalls.Should().BeEmpty("nothing needed repairing");
    }

    [Fact]
    public void Enable_leaves_a_copy_whose_relabel_is_still_refused_disabled()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher { RelabelSucceeds = false }
            .Pin("a", "Bedroom heater", enabled: false)
            .Pin("b", Neutral, enabled: false);

        PinnedShortcutScrub.Enable(launcher, Neutral, log: log.Add);

        launcher.RelabelCalls.Single().Ids.Should().Equal(
            ["a"],
            "the un-neutralised copy is the one to repair");
        launcher.EnableCalls.Single().Should().Equal(
            ["b"],
            "only the provably neutral copy may be re-enabled — 'a' still names the previous user's device");
        log.Should().ContainSingle(line => line.Contains("leaving them DISABLED", StringComparison.Ordinal));
    }

    [Fact]
    public void Enable_retries_the_refused_relabel_and_enables_the_copy_once_it_lands()
    {
        var launcher = new FakeLauncher().Pin("a", "Bedroom heater", enabled: false);

        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.RelabelCalls.Single().Ids.Should().Equal("a");
        launcher.Labels.Should().Equal([Neutral], "the retry rewrites the leaked label");
        launcher.EnableCalls.Single().Should().Equal("a");
        launcher.Calls.Should().Equal(
            ["relabel", "enable"],
            "the repair must precede the enable, never follow it");
    }

    [Fact]
    public void Enable_leaves_a_still_enabled_pinned_copy_completely_alone()
    {
        var launcher = new FakeLauncher()
            .Pin("a", "Bedroom heater")
            .Pin("b", "Hallway light");

        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.Calls.Should().BeEmpty(
            "an enabled copy with a real name was never disabled by the scrub, so it is this user's own tile");
        launcher.Labels.Should().Equal("Bedroom heater", "Hallway light");
    }

    [Fact]
    public void Enable_touches_nothing_when_no_copies_are_pinned()
    {
        var launcher = new FakeLauncher();

        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.Calls.Should().BeEmpty();
    }

    [Fact]
    public void Enable_survives_a_throwing_relabel_and_still_enables_the_neutral_copies()
    {
        var launcher = new FakeLauncher { RelabelThrows = new InvalidOperationException("dead binder") }
            .Pin("a", "Bedroom heater", enabled: false)
            .Pin("b", Neutral, enabled: false);

        var act = () => PinnedShortcutScrub.Enable(launcher, Neutral);

        act.Should().NotThrow();
        launcher.EnableCalls.Single().Should().Equal("b");
    }

    [Fact]
    public void A_refused_sign_out_relabel_is_repaired_by_the_next_sign_in()
    {
        var launcher = new FakeLauncher { RelabelSucceeds = false }.Pin("a", "Bedroom heater");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        launcher.Labels.Should().Equal(["Bedroom heater"], "the rate-limited scrub could not rewrite it");
        launcher.Enabled("a").Should().BeFalse("the disable half is not rate-limited and did land");

        launcher.RelabelSucceeds = true;
        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.Labels.Should().Equal([Neutral], "the sign-in repairs the label the sign-out could not");
        launcher.Enabled("a").Should().BeTrue("and only then is the copy safe to hand back as a live tile");
    }

    [Fact]
    public void A_relabel_refused_twice_never_becomes_a_live_tile_for_the_next_user()
    {
        var launcher = new FakeLauncher { RelabelSucceeds = false }.Pin("a", "Bedroom heater");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.Enabled("a").Should().BeFalse();
        launcher.EnableCalls.Should().BeEmpty("there was nothing safe to enable");
    }

    [Fact]
    public void Disable_reports_a_failure_when_the_pinned_set_cannot_be_enumerated()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher { ReadThrows = new InvalidOperationException("dead binder") }
            .Pin("a", "Bedroom heater");

        var result = PinnedShortcutScrub.Disable(launcher, Neutral, log.Add);

        result.Failed.Should().BeTrue("nothing was scrubbed, so surface 1 must not be booked green");
        result.Enumerated.Should().BeFalse();
        launcher.Calls.Should().BeEmpty();
        launcher.Enabled("a").Should().BeTrue("the previous session's tile is still live — that is the point");
        log.Should().ContainSingle(line => line.Contains("NOTHING was scrubbed", StringComparison.Ordinal));
    }

    [Fact]
    public void Disable_reports_a_failure_when_the_disable_half_throws_but_keeps_the_relabel()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher { DisableThrows = new InvalidOperationException("dead binder") }
            .Pin("a", "Bedroom heater");

        var result = PinnedShortcutScrub.Disable(launcher, Neutral, log.Add);

        result.Failed.Should().BeTrue();
        result.Relabelled.Should().BeTrue("the label half is independent and did land");
        result.Disabled.Should().BeFalse();
        launcher.Labels.Should().Equal([Neutral], "the relabel must not be taken down with the disable");
        log.Should().ContainSingle(line => line.Contains("STILL LAUNCHABLE", StringComparison.Ordinal));
    }

    [Fact]
    public void Disable_reports_success_when_only_the_relabel_was_refused()
    {
        var launcher = new FakeLauncher { RelabelSucceeds = false }.Pin("a", "Bedroom heater");

        var result = PinnedShortcutScrub.Disable(launcher, Neutral);

        result.Failed.Should().BeFalse("the launch half — the one that closes the ACL leak — did land");
        result.Relabelled.Should().BeFalse("but the residual is still reported honestly");
        result.Disabled.Should().BeTrue();
    }

    [Fact]
    public void Disable_reports_success_when_nothing_is_pinned()
    {
        PinnedShortcutScrub.Disable(new FakeLauncher(), Neutral).Failed.Should().BeFalse();
    }

    [Fact]
    public void Enable_kills_a_live_leftover_whose_sign_out_scrub_never_ran()
    {
        var log = new List<string>();
        var leftover = Control(1);
        var launcher = new FakeLauncher { ReadThrows = new InvalidOperationException("dead binder") }
            .Pin(leftover, "Bedroom heater");

        PinnedShortcutScrub.Disable(launcher, Neutral).Failed.Should().BeTrue();
        launcher.ReadThrows = null;

        PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(2, "Hallway light")], log.Add);

        launcher.Labels.Should().Equal([Neutral], "the leftover must stop naming A's device");
        launcher.DeepLink(leftover).Should().BeNull("and stop deep-linking into it");
        launcher.Enabled(leftover).Should().BeFalse("and stop being launchable");
        launcher.EnableCalls.Should().BeEmpty();
        log.Should().ContainSingle(line => line.Contains("still LIVE", StringComparison.Ordinal));
    }

    [Fact]
    public void Enable_survives_a_throwing_read_and_reports_it()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher { ReadThrows = new InvalidOperationException("dead binder") }
            .Pin(Control(1), Neutral, enabled: false);

        var act = () => PinnedShortcutScrub.Enable(launcher, Neutral, log: log.Add);

        act.Should().NotThrow();
        launcher.Calls.Should().BeEmpty();
        log.Should().ContainSingle(line => line.Contains("enumerating the pinned shortcuts failed", StringComparison.Ordinal));
    }

    [Fact]
    public void Enable_restores_every_pinned_copy_the_session_can_still_see()
    {
        var launcher = new FakeLauncher();
        for (var n = 1; n <= 8; n++)
        {
            launcher.Pin(Control(n), $"Device {n}");
        }

        PinnedShortcutScrub.Disable(launcher, Neutral);
        launcher.Labels.Should().NotBeEmpty().And.AllSatisfy(label => label.Should().Be(Neutral));

        var visible = Enumerable.Range(1, 8).Select(n => Visible(n, $"Device {n}")).ToArray();
        PinnedShortcutScrub.Enable(launcher, Neutral, visible);

        launcher.Labels.Should().Equal(Enumerable.Range(1, 8).Select(n => $"Device {n}"));
        for (var n = 1; n <= 8; n++)
        {
            launcher.Enabled(Control(n)).Should().BeTrue();
            launcher.DeepLink(Control(n)).Should().Be(
                Control(n),
                "the restored intent must carry the device's DeviceDeepLinkKeys again, not land on the app root");
        }
    }

    [Fact]
    public void Enable_restores_a_per_gang_pinned_copy_under_its_own_gang_id()
    {
        var device = Device(1);
        var launcher = new FakeLauncher()
            .Pin(DeviceControlGangs.FormatControlId(device, 2), Neutral, enabled: false);

        PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            [
                new ShortcutEntry(device, 1, "Socket — Gang 1", "Socket — Gang 1", 0),
                new ShortcutEntry(device, 2, "Socket — Gang 2", "Socket — Gang 2", 1),
            ]);

        var restored = launcher.RestoreCalls.Single().Single();
        restored.Id.Should().Be(DeviceControlGangs.FormatControlId(device, 2));
        restored.ChannelIndex.Should().Be(2, "the gang the user pinned, never the first entry of the plan");
        restored.ShortLabel.Should().Be("Socket — Gang 2");
        launcher.Enabled(DeviceControlGangs.FormatControlId(device, 2)).Should().BeTrue();
    }

    [Fact]
    public void Enable_leaves_a_copy_the_session_cannot_see_neutral_and_disabled()
    {
        var mine = Control(1);
        var theirs = Control(2);
        var launcher = new FakeLauncher()
            .Pin(mine, Neutral, enabled: false)
            .Pin(theirs, Neutral, enabled: false);

        PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        launcher.EnableCalls.Single().Should().Equal([mine]);
        launcher.Enabled(theirs).Should().BeFalse();
        launcher.Labels.Should().Equal(["Bedroom heater", Neutral]);
    }

    [Fact]
    public void Enable_treats_an_empty_visible_list_as_sees_nothing_rather_than_unknown()
    {
        var launcher = new FakeLauncher().Pin(Control(1), Neutral, enabled: false);

        PinnedShortcutScrub.Enable(launcher, Neutral, []);

        launcher.EnableCalls.Should().BeEmpty();
        launcher.Enabled(Control(1)).Should().BeFalse();
    }

    [Fact]
    public void Enable_still_enables_a_visible_copy_when_the_restore_is_refused()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher { RestoreSucceeds = false }.Pin(Control(1), Neutral, enabled: false);

        PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")], log.Add);

        launcher.EnableCalls.Single().Should().Equal([Control(1)]);
        launcher.Labels.Should().Equal([Neutral], "the refused restore changed nothing");
        log.Should().ContainSingle(line => line.Contains("could not be restored", StringComparison.Ordinal));
    }

    [Fact]
    public void Enable_survives_a_throwing_restore()
    {
        var launcher = new FakeLauncher { RestoreThrows = new InvalidOperationException("dead binder") }
            .Pin(Control(1), Neutral, enabled: false);

        var act = () => PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        act.Should().NotThrow();
        launcher.EnableCalls.Single().Should().Equal([Control(1)]);
    }

    [Fact]
    public void Enable_restores_the_baby_monitor_copy_with_its_fixed_label_when_offered()
    {
        var launcher = new FakeLauncher().Pin(BabyMonitorShortcuts.ReservedId, "Bedroom monitor");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        var result = PinnedShortcutScrub.Enable(launcher, Neutral, [], babyMonitorOffered: true);

        launcher.Enabled(BabyMonitorShortcuts.ReservedId).Should().BeTrue();
        launcher.Labels.Should().Equal([BabyMonitorShortcuts.Label]);
        result.RestoreOutstanding.Should().BeFalse();
    }

    [Fact]
    public void Enable_leaves_the_baby_monitor_copy_neutral_and_disabled_when_not_offered()
    {
        var launcher = new FakeLauncher().Pin(BabyMonitorShortcuts.ReservedId, "Bedroom monitor");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        var result = PinnedShortcutScrub.Enable(launcher, Neutral, []);

        launcher.Enabled(BabyMonitorShortcuts.ReservedId).Should().BeFalse();
        launcher.Labels.Should().Equal([Neutral]);
        result.RestoreOutstanding.Should().BeFalse();
    }

    [Fact]
    public void Enable_does_not_book_a_refused_baby_monitor_restore_as_unrestored()
    {
        var launcher = new FakeLauncher { RestoreSucceeds = false }.Pin(BabyMonitorShortcuts.ReservedId, Neutral, enabled: false);

        var result = PinnedShortcutScrub.Enable(launcher, Neutral, [], babyMonitorOffered: true);

        launcher.Enabled(BabyMonitorShortcuts.ReservedId).Should().BeTrue();
        result.RestoreOutstanding.Should().BeFalse("the publisher repairs this copy when the monitor is offered, not a device list");
    }

    [Fact]
    public void Enable_leaves_a_pinned_id_that_is_not_a_control_id_completely_alone()
    {
        var launcher = new FakeLauncher().Pin("open-scenes", "Scenes");

        PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        launcher.Calls.Should().BeEmpty();
        launcher.Labels.Should().Equal(["Scenes"]);
    }

    [Fact]
    public void A_pinned_id_that_is_not_a_control_id_is_still_reversed_by_the_sign_in_after_a_scrub()
    {
        var launcher = new FakeLauncher().Pin("open-scenes", "Scenes");

        PinnedShortcutScrub.Disable(launcher, Neutral).Failed.Should().BeFalse();
        launcher.Labels.Should().Equal(
            [Neutral],
            "the sign-out half made this copy its business — it relabelled it");
        launcher.Enabled("open-scenes").Should().BeFalse("and disabled it");

        PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        launcher.Enabled("open-scenes").Should().BeTrue(
            "what Disable neutralised and disabled, Enable owes the inverse of — leaving it neutral AND dead is " +
            "the permanent affordance failure this exists to eliminate");
    }

    [Fact]
    public void A_pinned_id_that_is_not_a_control_id_is_reversed_without_a_device_list_too()
    {
        var launcher = new FakeLauncher().Pin("open-scenes", "Scenes");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.Enabled("open-scenes").Should().BeTrue();
    }

    [Fact]
    public void Enable_does_not_book_a_non_control_id_as_unrestored()
    {
        var launcher = new FakeLauncher().Pin("open-scenes", "Scenes");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        var result = PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        launcher.Enabled("open-scenes").Should().BeTrue("the scrub still has to be reversible");
        result.Unrestored.Should().BeEmpty(
            "no device list can ever produce a label for an id that is not a control id");
        result.RestoreOutstanding.Should().BeFalse(
            "or the caller re-runs the whole pinned round trip on every republish, forever");
    }

    [Fact]
    public void Enable_does_not_book_a_non_control_id_as_unrestored_without_a_device_list_either()
    {
        var launcher = new FakeLauncher().Pin("open-scenes", "Scenes");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        var result = PinnedShortcutScrub.Enable(launcher, Neutral);

        launcher.Enabled("open-scenes").Should().BeTrue();
        result.RestoreOutstanding.Should().BeFalse();
    }

    [Fact]
    public void Enable_still_reports_the_control_ids_it_could_not_restore_alongside_a_non_control_id()
    {
        var launcher = new FakeLauncher().Pin(Control(1), "Bedroom heater").Pin("open-scenes", "Scenes");

        PinnedShortcutScrub.Disable(launcher, Neutral);
        var result = PinnedShortcutScrub.Enable(launcher, Neutral);

        result.Unrestored.Should().Equal(
            [Control(1)],
            "the control id is repairable by the next device fetch; the 'open-scenes' pin never will be");
    }

    [Fact]
    public void Enable_does_not_book_a_non_control_id_it_had_to_relabel_itself_as_unrestored()
    {
        var launcher = new FakeLauncher().Pin("open-scenes", "Scenes", enabled: false);

        var result = PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        launcher.Labels.Should().Equal([Neutral], "the refused sign-out relabel is re-attempted here");
        launcher.Enabled("open-scenes").Should().BeTrue("and the copy is handed back live, exactly as before");
        result.RestoreOutstanding.Should().BeFalse("but it is not a debt any device list could ever settle");
    }

    [Fact]
    public void Enable_never_borrows_a_sibling_gangs_label_for_a_pinned_gang_that_no_longer_resolves()
    {
        var log = new List<string>();
        var socket = Device(1);
        var deskLamp = DeviceControlGangs.FormatControlId(socket, 2);
        var launcher = new FakeLauncher().Pin(deskLamp, Neutral, enabled: false);

        PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            [new ShortcutEntry(socket, 1, "Router", "Router", 0)],
            log.Add);

        launcher.RestoreCalls.Should().BeEmpty(
            "no Restore may be emitted for the surviving :ch2 pin — there is no label for gang 2 to restore");
        launcher.Labels.Should().Equal([Neutral], "and certainly not gang 1's name");
        launcher.Enabled(deskLamp).Should().BeTrue(
            "it still addresses a device this session can see, so it is re-enabled, just not rewritten");
        log.Should().ContainSingle(line => line.Contains(
            "gang that no longer resolves",
            StringComparison.Ordinal));
    }

    [Fact]
    public void Enable_still_restores_a_pinned_gang_the_session_reports_under_the_same_index()
    {
        var socket = Device(1);
        var gang2 = DeviceControlGangs.FormatControlId(socket, 2);
        var launcher = new FakeLauncher().Pin(gang2, Neutral, enabled: false);

        PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            [new ShortcutEntry(socket, 2, "Desk lamp", "Desk lamp", 0)]);

        launcher.RestoreCalls.Single().Single().ShortLabel.Should().Be("Desk lamp");
        launcher.RestoreCalls.Single().Single().ChannelIndex.Should().Be(2);
    }

    [Fact]
    public void Enable_reports_the_copies_it_re_enabled_but_could_not_restore()
    {
        var log = new List<string>();
        var launcher = new FakeLauncher();
        for (var n = 1; n <= 8; n++)
        {
            launcher.Pin(Control(n), $"Device {n}");
        }

        PinnedShortcutScrub.Disable(launcher, Neutral);

        var result = PinnedShortcutScrub.Enable(launcher, Neutral, visible: null, log.Add);

        result.RestoreOutstanding.Should().BeTrue(
            "eight live tiles read the signed-out message and open the app root — nothing about that is finished");
        result.Unrestored.Should().Equal(
            Enumerable.Range(1, 8).Select(Control),
            "every one of them, not just the four a re-publish could ever reach");
        launcher.Labels.Should().NotBeEmpty().And.AllSatisfy(label => label.Should().Be(Neutral));
        log.Should().ContainSingle(line => line.Contains(
            "no device list to restore them from",
            StringComparison.Ordinal));
    }

    [Fact]
    public void A_later_device_list_settles_what_the_offline_sign_in_could_not_restore()
    {
        var launcher = new FakeLauncher();
        for (var n = 1; n <= 8; n++)
        {
            launcher.Pin(Control(n), $"Device {n}");
        }

        PinnedShortcutScrub.Disable(launcher, Neutral);
        var owed = PinnedShortcutScrub.Enable(launcher, Neutral, visible: null);
        owed.RestoreOutstanding.Should().BeTrue();

        var settled = PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            Enumerable.Range(1, 8).Select(n => Visible(n, $"Device {n}")).ToArray());

        settled.RestoreOutstanding.Should().BeFalse("nothing is owed once every copy has its own name back");
        settled.Unrestored.Should().BeEmpty();
        launcher.Labels.Should().Equal(Enumerable.Range(1, 8).Select(n => $"Device {n}"));
        for (var n = 1; n <= 8; n++)
        {
            launcher.DeepLink(Control(n)).Should().Be(
                Control(n),
                "the deferred restore must give the deep link back too, not just the label");
        }
    }

    [Fact]
    public void Enable_reports_a_refused_restore_as_still_owed()
    {
        var launcher = new FakeLauncher { RestoreSucceeds = false }.Pin(Control(1), Neutral, enabled: false);

        var result = PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        result.Unrestored.Should().Equal([Control(1)]);
    }

    [Fact]
    public void Enable_owes_nothing_when_every_copy_came_back_with_its_own_name()
    {
        var launcher = new FakeLauncher().Pin(Control(1), Neutral, enabled: false);

        var result = PinnedShortcutScrub.Enable(launcher, Neutral, [Visible(1, "Bedroom heater")]);

        result.RestoreOutstanding.Should().BeFalse();
    }

    [Fact]
    public void Enable_owes_nothing_for_a_copy_no_device_list_could_ever_name()
    {
        var socket = Device(1);
        var launcher = new FakeLauncher()
            .Pin(DeviceControlGangs.FormatControlId(socket, 2), Neutral, enabled: false);

        var result = PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            [new ShortcutEntry(socket, 1, "Router", "Router", 0)]);

        result.RestoreOutstanding.Should().BeFalse();
    }

    [Fact]
    public void A_background_401_and_a_same_user_re_auth_restores_every_pinned_tile()
    {
        var launcher = new FakeLauncher();
        for (var n = 1; n <= 8; n++)
        {
            launcher.Pin(Control(n), $"Device {n}");
        }

        PinnedShortcutScrub.Disable(launcher, Neutral).Failed.Should().BeFalse();
        launcher.Labels.Should().NotBeEmpty().And.AllSatisfy(label => label.Should().Be(Neutral));
        for (var n = 1; n <= 8; n++)
        {
            launcher.Enabled(Control(n)).Should().BeFalse();
        }

        PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            Enumerable.Range(1, 8).Select(n => Visible(n, $"Device {n}")).ToArray());

        launcher.Labels.Should().NotContain(
            Neutral,
            "nothing may be left reading the signed-out message after the same user signs back in");
        for (var n = 1; n <= 8; n++)
        {
            launcher.Enabled(Control(n)).Should().BeTrue();
        }
    }

    [Fact]
    public void Enable_only_ever_restores_an_id_that_round_trips_to_its_own_control_id()
    {
        var device = Device(1);
        var launcher = new FakeLauncher()
            .Pin(Control(2), Neutral, enabled: false)
            .Pin(DeviceControlGangs.FormatControlId(device, 3), Neutral, enabled: false);

        PinnedShortcutScrub.Enable(
            launcher,
            Neutral,
            [
                Visible(2, "Bedroom heater"),
                new ShortcutEntry(device, 3, "Socket — Gang 3", "Socket — Gang 3", 0),
            ]);

        launcher.RestoreCalls.Single().Should().NotBeEmpty().And.AllSatisfy(entry => entry.Id.Should().Be(
            entry.ChannelIndex is int index
                ? DeviceControlGangs.FormatControlId(entry.DeviceId, index)
                : entry.DeviceId.ToString()));
    }

    private static Guid Device(int n) => new($"0000000{n}-0000-0000-0000-000000000000");

    private static string Control(int n) => Device(n).ToString();

    private static ShortcutEntry Visible(int n, string label) => new(Device(n), null, label, label, 0);

    private sealed class FakeLauncher : IPinnedShortcutSurface
    {
        private readonly List<Copy> pinned = [];

        public bool RelabelSucceeds { get; set; } = true;

        public bool RestoreSucceeds { get; set; } = true;

        public Exception? RelabelThrows { get; set; }

        public Exception? RestoreThrows { get; set; }

        public Exception? DisableThrows { get; set; }

        public Exception? ReadThrows { get; set; }

        public List<string> Calls { get; } = [];

        public List<(IReadOnlyList<string> Ids, string Message)> RelabelCalls { get; } = [];

        public List<(IReadOnlyList<string> Ids, string Message)> DisableCalls { get; } = [];

        public List<IReadOnlyList<string>> EnableCalls { get; } = [];

        public List<IReadOnlyList<PinnedShortcutRestore>> RestoreCalls { get; } = [];

        public IReadOnlyList<string?> Labels => pinned.Select(copy => copy.Label).ToList();

        public FakeLauncher Pin(string id, string? label, bool enabled = true)
        {
            pinned.Add(new Copy(id, label, enabled) { DeepLink = id });
            return this;
        }

        public bool Enabled(string id) => pinned.Single(copy => copy.Id == id).IsEnabled;

        public string? DeepLink(string id) => pinned.Single(copy => copy.Id == id).DeepLink;

        public IReadOnlyList<PinnedShortcutSnapshot> ReadPinned()
        {
            if (ReadThrows is not null)
            {
                throw ReadThrows;
            }

            return pinned.Select(copy => new PinnedShortcutSnapshot(copy.Id, copy.Label, copy.IsEnabled)).ToList();
        }

        public bool Relabel(IReadOnlyList<string> ids, string message)
        {
            Calls.Add("relabel");
            RelabelCalls.Add((ids.ToArray(), message));
            if (RelabelThrows is not null)
            {
                throw RelabelThrows;
            }

            if (!RelabelSucceeds)
            {
                return false;
            }

            foreach (var copy in pinned.Where(copy => ids.Contains(copy.Id)))
            {
                copy.Label = message;

                copy.DeepLink = null;
            }

            return true;
        }

        public void Disable(IReadOnlyList<string> ids, string message)
        {
            Calls.Add("disable");
            DisableCalls.Add((ids.ToArray(), message));
            if (DisableThrows is not null)
            {
                throw DisableThrows;
            }

            foreach (var copy in pinned.Where(copy => ids.Contains(copy.Id)))
            {
                copy.IsEnabled = false;
            }
        }

        public void Enable(IReadOnlyList<string> ids)
        {
            Calls.Add("enable");
            EnableCalls.Add(ids.ToArray());
            foreach (var copy in pinned.Where(copy => ids.Contains(copy.Id)))
            {
                copy.IsEnabled = true;
            }
        }

        public bool Restore(IReadOnlyList<PinnedShortcutRestore> entries)
        {
            Calls.Add("restore");
            RestoreCalls.Add(entries.ToArray());
            if (RestoreThrows is not null)
            {
                throw RestoreThrows;
            }

            if (!RestoreSucceeds)
            {
                return false;
            }

            foreach (var entry in entries)
            {
                var copy = pinned.FirstOrDefault(copy => copy.Id == entry.Id);
                if (copy is null)
                {
                    continue;
                }

                copy.Label = entry.ShortLabel;
                copy.DeepLink = entry.ChannelIndex is int index
                    ? DeviceControlGangs.FormatControlId(entry.DeviceId, index)
                    : entry.DeviceId.ToString();
            }

            return true;
        }

        private sealed class Copy(string id, string? label, bool isEnabled)
        {
            public string Id { get; } = id;

            public string? Label { get; set; } = label;

            public bool IsEnabled { get; set; } = isEnabled;

            public string? DeepLink { get; set; }
        }
    }
}
