using AwesomeAssertions;
using Reeve.Mobile.Core.Abstractions;
using Reeve.Mobile.Core.Android;
using Reeve.Mobile.Core.BabyMonitor;
using Reeve.Mobile.Core.Devices;

namespace Reeve.Mobile.Tests;

public sealed class DynamicShortcutLauncherTests
{
    private sealed class FakeLauncher : IDynamicShortcutSurface
    {
        public Dictionary<string, int> Dynamic { get; } = [];
        public List<string> Pushed { get; } = [];
        public List<string> Removed { get; } = [];
        public bool RateLimited { get; set; }
        public PinnedShortcutSnapshot? Pinned { get; set; }
        public List<string> PinnedCalls { get; } = [];

        public bool IsRateLimited() => RateLimited;

        public IReadOnlyList<DynamicShortcutSnapshot> ReadDynamic()
            => [.. Dynamic.Select(pair => new DynamicShortcutSnapshot(pair.Key, pair.Value))];

        public void RemoveDynamic(IReadOnlyList<string> ids)
        {
            foreach (var id in ids)
            {
                Dynamic.Remove(id);
                Removed.Add(id);
            }
        }

        public bool PushDevice(ShortcutEntry entry)
        {
            var id = DynamicShortcutLauncher.ShortcutIdFor(entry);
            Dynamic[id] = entry.RankIndex;
            Pushed.Add(id);
            return true;
        }

        public bool PushBabyMonitor()
        {
            Dynamic[BabyMonitorShortcuts.ReservedId] = 0;
            Pushed.Add(BabyMonitorShortcuts.ReservedId);
            return true;
        }

        public PinnedShortcutSnapshot? ReadPinnedBabyMonitor() => Pinned;

        public void RefreshPinnedBabyMonitor() => PinnedCalls.Add("refresh");

        public void EnablePinnedBabyMonitor() => PinnedCalls.Add("enable");

        public void DisablePinnedBabyMonitor() => PinnedCalls.Add("disable");

        public void SignOut() => Dynamic.Clear();

        public IEnumerable<string> RemovedDevices => Removed.Where(id => id != BabyMonitorShortcuts.ReservedId);
    }

    private static ShortcutEntry Entry(int rank) => new(Guid.NewGuid(), null, $"Device {rank}", $"Device {rank}", rank);

    private static string Id(ShortcutEntry entry) => DynamicShortcutLauncher.ShortcutIdFor(entry);

    [Fact]
    public void Offering_after_an_account_switch_never_puts_the_previous_accounts_favourites_back()
    {
        var launcher = new FakeLauncher();
        ShortcutEntry[] aFavourites = [Entry(0), Entry(1)];
        DynamicShortcutLauncher.Publish(launcher, aFavourites, false, () => true);

        launcher.SignOut();
        launcher.Pushed.Clear();
        DynamicShortcutLauncher.SetOffered(launcher, true, () => true);

        launcher.Pushed.Should().Equal(BabyMonitorShortcuts.ReservedId);
        launcher.Dynamic.Keys.Should().BeEquivalentTo([BabyMonitorShortcuts.ReservedId]);
    }

    [Fact]
    public void Entries_selected_under_a_session_that_has_ended_are_not_pushed_and_nothing_is_removed()
    {
        var launcher = new FakeLauncher();
        var onLauncher = Entry(0);
        launcher.Dynamic[Id(onLauncher)] = 0;

        DynamicShortcutLauncher.Publish(launcher, [Entry(1), Entry(2)], false, () => false);

        launcher.Pushed.Should().BeEmpty();
        launcher.Removed.Should().BeEmpty();
    }

    [Fact]
    public void An_empty_publish_is_pure_removal_and_is_not_gated_by_the_session()
    {
        var launcher = new FakeLauncher();
        launcher.Dynamic[Id(Entry(0))] = 0;

        DynamicShortcutLauncher.Publish(launcher, [], false, () => false);

        launcher.Dynamic.Should().BeEmpty();
    }

    [Fact]
    public void A_rate_limited_publish_still_removes_what_is_no_longer_selected_and_pushes_nothing()
    {
        var launcher = new FakeLauncher { RateLimited = true };
        var gone = Entry(0);
        launcher.Dynamic[Id(gone)] = 0;
        var kept = Entry(1);

        DynamicShortcutLauncher.Publish(launcher, [kept], false, () => true);

        launcher.RemovedDevices.Should().Equal(Id(gone));
        launcher.Pushed.Should().BeEmpty();
    }

    [Fact]
    public void Withdrawing_the_shortcut_works_while_rate_limited_and_disables_the_pinned_copy()
    {
        var launcher = new FakeLauncher { RateLimited = true, Pinned = new PinnedShortcutSnapshot(BabyMonitorShortcuts.ReservedId, "Baby monitor", true) };
        launcher.Dynamic[BabyMonitorShortcuts.ReservedId] = 0;

        DynamicShortcutLauncher.SetOffered(launcher, false, () => false);

        launcher.Dynamic.Should().BeEmpty();
        launcher.PinnedCalls.Should().Equal("disable");
    }

    [Fact]
    public void Withdrawing_with_nothing_on_the_launcher_is_a_quiet_no_op()
    {
        var launcher = new FakeLauncher();

        DynamicShortcutLauncher.SetOffered(launcher, false, () => true);

        launcher.Pushed.Should().BeEmpty();
        launcher.PinnedCalls.Should().BeEmpty();
    }

    [Fact]
    public void An_offer_made_under_a_session_that_has_ended_pushes_nothing()
    {
        var launcher = new FakeLauncher();

        DynamicShortcutLauncher.SetOffered(launcher, true, () => false);

        launcher.Pushed.Should().BeEmpty();
    }

    [Fact]
    public void An_offer_makes_room_by_dropping_the_lowest_ranked_device_already_on_the_launcher()
    {
        var launcher = new FakeLauncher();
        var devices = Enumerable.Range(0, DynamicShortcutPlan.MaxDynamicShortcuts).Select(Entry).ToArray();
        DynamicShortcutLauncher.Publish(launcher, devices, false, () => true);
        launcher.Pushed.Clear();

        DynamicShortcutLauncher.SetOffered(launcher, true, () => true);

        launcher.RemovedDevices.Should().Equal(Id(devices[^1]));
        launcher.Dynamic.Keys.Should().NotContain(Id(devices[^1]));
        launcher.Dynamic.Should().HaveCount(DynamicShortcutPlan.MaxDynamicShortcuts);
        launcher.Dynamic.Keys.Should().Contain(BabyMonitorShortcuts.ReservedId);
        launcher.Pushed.Should().Equal(BabyMonitorShortcuts.ReservedId);
    }

    [Fact]
    public void An_offered_publish_leaves_a_slot_for_the_shortcut_and_never_treats_it_as_stale()
    {
        var launcher = new FakeLauncher();
        launcher.Dynamic[BabyMonitorShortcuts.ReservedId] = 0;
        var devices = Enumerable.Range(0, 6).Select(Entry).ToArray();

        DynamicShortcutLauncher.Publish(launcher, devices, true, () => true);

        launcher.Dynamic.Keys.Should().BeEquivalentTo(
            devices.Take(DynamicShortcutPlan.MaxDynamicShortcuts - 1).Select(Id).Append(BabyMonitorShortcuts.ReservedId));
        launcher.Removed.Should().NotContain(BabyMonitorShortcuts.ReservedId);
    }

    [Fact]
    public void An_offer_restores_and_enables_a_pinned_copy_that_is_disabled()
    {
        var launcher = new FakeLauncher { Pinned = new PinnedShortcutSnapshot(BabyMonitorShortcuts.ReservedId, "x", false) };

        DynamicShortcutLauncher.SetOffered(launcher, true, () => true);

        launcher.PinnedCalls.Should().Equal("refresh", "enable");
    }
}
