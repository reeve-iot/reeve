using System.Collections.Concurrent;
using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginDeviceOwnershipIndexTests
{
    private static readonly Guid InstanceA = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid InstanceB = Guid.Parse("00000000-0000-0000-0000-0000000000a2");
    private static readonly Guid LogicalA = Guid.Parse("00000000-0000-0000-0000-0000000000b1");
    private static readonly Guid LogicalB = Guid.Parse("00000000-0000-0000-0000-0000000000b2");

    private static SourceRecord Source(Guid instance, string externalId, int priority = 0, string type = "lock") =>
        new(instance, externalId, priority, type);

    private static DeviceRecord Device(Guid id, params SourceRecord[] sources) =>
        new(id, "device", "Light", null, 1, [.. sources]);

    private static OwnershipBase BaseOf(params DeviceRecord[] devices) => OwnershipBase.From(devices);

    private static PluginDeviceOwnershipIndex IndexWith(params DeviceRecord[] devices)
    {
        var index = new PluginDeviceOwnershipIndex();
        index.ReplaceAll(BaseOf(devices), index.Stamp);
        return index;
    }

    [Fact]
    public void Lookup_returns_false_for_an_unknown_external_id()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.TryGet(InstanceA, "0xdoesnotexist", out _).Should().BeFalse();
    }

    [Fact]
    public void Upsert_then_lookup_returns_owner_logical_and_type()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xlock01", new OwnedDevice(InstanceA, LogicalA, "lock"));

        index.TryGet(InstanceA, "0xlock01", out var owned).Should().BeTrue();
        owned.Should().Be(new OwnedDevice(InstanceA, LogicalA, "lock"));
    }

    [Fact]
    public void Upsert_trims_the_external_id_and_ignores_an_empty_one()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("  0xlock01 ", new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.Upsert("   ", new OwnedDevice(InstanceA, LogicalA, "lock"));

        index.TryGet(InstanceA, "0xlock01", out _).Should().BeTrue();
        index.TryGet(InstanceA, "", out _).Should().BeFalse();
        index.Stamp.Should().Be(1, "the empty id wrote nothing");
    }

    [Fact]
    public void Upsert_replaces_an_existing_entry_for_the_same_key()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xlock01", new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.Upsert("0xlock01", new OwnedDevice(InstanceA, LogicalA, "climate"));

        index.TryGet(InstanceA, "0xlock01", out var owned).Should().BeTrue();
        owned.DeviceType.Should().Be("climate");
    }

    [Fact]
    public void Remove_drops_the_entry()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xlock01", new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.Remove(InstanceA, "0xlock01");
        index.TryGet(InstanceA, "0xlock01", out _).Should().BeFalse();
    }

    [Fact]
    public void Multi_source_device_stays_reachable_by_id_until_its_last_source_detaches()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xsource-a", new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.Upsert("0xsource-b", new OwnedDevice(InstanceA, LogicalA, "lock"));

        index.Remove(InstanceA, "0xsource-a");
        index.TryGetByLogicalId(LogicalA, out _).Should().BeTrue("0xsource-b still feeds the device");
        index.TryGet(InstanceA, "0xsource-b", out _).Should().BeTrue();

        index.Remove(InstanceA, "0xsource-b");
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
    }

    [Fact]
    public void Two_instances_reporting_one_external_id_resolve_to_their_own_owners()
    {
        var index = IndexWith(
            Device(LogicalA, Source(InstanceA, "0xshared")),
            Device(LogicalB, Source(InstanceB, "0xshared", type: "light")));

        index.TryGet(InstanceA, "0xshared", out var a).Should().BeTrue();
        index.TryGet(InstanceB, "0xshared", out var b).Should().BeTrue();
        a.LogicalDeviceId.Should().Be(LogicalA);
        b.LogicalDeviceId.Should().Be(LogicalB);
        b.DeviceType.Should().Be("light");
    }

    [Fact]
    public void Two_local_upserts_of_one_external_id_from_two_instances_do_not_collide()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xshared", new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.Upsert("0xshared", new OwnedDevice(InstanceB, LogicalB, "light"));

        index.TryGet(InstanceA, "0xshared", out var a).Should().BeTrue();
        index.TryGet(InstanceB, "0xshared", out var b).Should().BeTrue();
        a.LogicalDeviceId.Should().Be(LogicalA);
        b.LogicalDeviceId.Should().Be(LogicalB);

        index.Remove(InstanceA, "0xshared");
        index.TryGet(InstanceA, "0xshared", out _).Should().BeFalse();
        index.TryGet(InstanceB, "0xshared", out _).Should().BeTrue("removing one instance's source leaves the other's");
    }

    [Fact]
    public void TryGetByLogicalId_answers_the_highest_priority_source()
    {
        var index = IndexWith(Device(LogicalA,
            Source(InstanceB, "0xsecondary", priority: 1, type: "light"),
            Source(InstanceA, "0xprimary", priority: 0, type: "lock"),
            Source(InstanceA, "0xthird", priority: 2, type: "switch")));

        index.TryGetByLogicalId(LogicalA, out var owned).Should().BeTrue();
        owned.Should().Be(new OwnedDevice(InstanceA, LogicalA, "lock"));
    }

    [Fact]
    public void Reverse_lookups_do_not_allocate_when_the_overlay_is_empty()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceA, "0xprimary")));
        for (var i = 0; i < 100; i++)
        {
            index.TryGetByLogicalId(LogicalA, out _).Should().BeTrue();
            index.TryGetSource(LogicalA, "0xprimary", out _).Should().BeTrue();
        }

        var allocated = ThreadAllocations.During(10_000, () =>
        {
            index.TryGetByLogicalId(LogicalA, out _);
            index.TryGetSource(LogicalA, "0xprimary", out _);
        });

        allocated.Should().Be(0);
    }

    [Fact]
    public void TryGetByLogicalId_breaks_a_priority_tie_by_instance_then_external_id()
    {
        var byInstance = IndexWith(Device(LogicalA,
            Source(InstanceB, "0xa", type: "light"),
            Source(InstanceA, "0xz", type: "lock")));
        byInstance.TryGetByLogicalId(LogicalA, out var first).Should().BeTrue();
        first.PluginInstanceId.Should().Be(InstanceA);

        var byExternalId = IndexWith(Device(LogicalA,
            Source(InstanceA, "0xb", type: "light"),
            Source(InstanceA, "0xa", type: "lock")));
        byExternalId.TryGetByLogicalId(LogicalA, out var second).Should().BeTrue();
        second.DeviceType.Should().Be("lock");
    }

    [Fact]
    public void A_local_attach_ranks_below_the_base_sources_of_its_device()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceB, "0xbase", priority: 5, type: "light")));
        index.Upsert("0xattached", new OwnedDevice(InstanceA, LogicalA, "lock"));

        index.TryGetByLogicalId(LogicalA, out var owned).Should().BeTrue();
        owned.DeviceType.Should().Be("light", "an attached source is appended last, whatever its instance id sorts to");
    }

    [Fact]
    public void A_local_update_of_a_source_keeps_its_priority()
    {
        var index = IndexWith(Device(LogicalA,
            Source(InstanceA, "0xprimary", priority: 0, type: "lock"),
            Source(InstanceB, "0xsecondary", priority: 1, type: "light")));
        index.Upsert("0xprimary", new OwnedDevice(InstanceA, LogicalA, "climate"));

        index.TryGetByLogicalId(LogicalA, out var owned).Should().BeTrue();
        owned.Should().Be(new OwnedDevice(InstanceA, LogicalA, "climate"));
    }

    [Fact]
    public void A_rehomed_source_stops_feeding_its_old_device_and_ranks_last_on_the_new_one()
    {
        var index = IndexWith(
            Device(LogicalA, Source(InstanceA, "0xmoved")),
            Device(LogicalB, Source(InstanceB, "0xhome", priority: 3, type: "light")));
        index.Upsert("0xmoved", new OwnedDevice(InstanceA, LogicalB, "lock"));

        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
        index.TryGetByLogicalId(LogicalB, out var owned).Should().BeTrue();
        owned.DeviceType.Should().Be("light");
        index.TryGetSource(LogicalB, "0xmoved", out var moved).Should().BeTrue();
        moved.LogicalDeviceId.Should().Be(LogicalB);
    }

    [Fact]
    public void TryGetSource_answers_that_devices_source_with_that_external_id()
    {
        var index = IndexWith(
            Device(LogicalA, Source(InstanceA, "0xone", type: "lock"), Source(InstanceB, "0xtwo", priority: 1, type: "light")),
            Device(LogicalB, Source(InstanceB, "0xone", type: "climate")));

        index.TryGetSource(LogicalA, "0xtwo", out var two).Should().BeTrue();
        two.Should().Be(new OwnedDevice(InstanceB, LogicalA, "light"));
        index.TryGetSource(LogicalA, "0xone", out var one).Should().BeTrue();
        one.DeviceType.Should().Be("lock");
        index.TryGetSource(LogicalB, "0xtwo", out _).Should().BeFalse("that source belongs to another device");
        index.TryGetSource(LogicalB, "0xone", out var other).Should().BeTrue();
        other.DeviceType.Should().Be("climate");
    }

    [Fact]
    public void TryGetSource_with_two_instances_on_one_external_id_picks_by_the_priority_order()
    {
        var index = IndexWith(Device(LogicalA,
            Source(InstanceB, "0xboth", priority: 0, type: "light"),
            Source(InstanceA, "0xboth", priority: 0, type: "lock")));

        index.TryGetSource(LogicalA, "0xboth", out var owned).Should().BeTrue();
        owned.PluginInstanceId.Should().Be(InstanceA);
    }

    [Fact]
    public void ReplaceAll_replaces_the_whole_base()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceA, "0xold")));
        index.ReplaceAll(BaseOf(Device(LogicalB, Source(InstanceA, "0xnew"))), index.Stamp);

        index.TryGet(InstanceA, "0xold", out _).Should().BeFalse();
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
        index.TryGet(InstanceA, "0xnew", out _).Should().BeTrue();
    }

    [Fact]
    public void A_device_discovered_after_the_threshold_survives_ReplaceAll()
    {
        var index = new PluginDeviceOwnershipIndex();
        var threshold = index.Stamp;
        index.Upsert("0xnew", new OwnedDevice(InstanceA, LogicalA, "lock"));

        index.ReplaceAll(BaseOf(Device(LogicalB, Source(InstanceB, "0xother"))), threshold);

        index.TryGet(InstanceA, "0xnew", out _).Should().BeTrue();
        index.TryGetByLogicalId(LogicalA, out _).Should().BeTrue();
        index.TryGet(InstanceB, "0xother", out _).Should().BeTrue();
    }

    [Fact]
    public void A_local_write_stamped_at_the_threshold_is_pruned()
    {
        var index = new PluginDeviceOwnershipIndex();
        index.Upsert("0xnew", new OwnedDevice(InstanceA, LogicalA, "lock"));
        var stamped = index.Stamp;

        index.ReplaceAll(OwnershipBase.Empty, stamped - 1);
        index.TryGet(InstanceA, "0xnew", out _).Should().BeTrue("a write after the threshold is kept");

        index.ReplaceAll(OwnershipBase.Empty, stamped);
        index.TryGet(InstanceA, "0xnew", out _).Should().BeFalse("a write at the threshold is part of what the base was built after");
    }

    [Fact]
    public void A_local_remove_after_the_threshold_hides_a_source_the_new_base_still_has()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceA, "0xgone")));
        var threshold = index.Stamp;
        index.Remove(InstanceA, "0xgone");

        index.ReplaceAll(BaseOf(Device(LogicalA, Source(InstanceA, "0xgone"))), threshold);

        index.TryGet(InstanceA, "0xgone", out _).Should().BeFalse();
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
        index.TryGetSource(LogicalA, "0xgone", out _).Should().BeFalse();

        index.ReplaceAll(BaseOf(Device(LogicalA, Source(InstanceA, "0xgone"))), index.Stamp);
        index.TryGet(InstanceA, "0xgone", out _).Should().BeTrue("a later install that began after the remove sees the database's value");
    }

    [Fact]
    public void A_rehome_after_the_threshold_wins_over_the_new_base()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceA, "0xmoved")), Device(LogicalB, Source(InstanceB, "0xhome")));
        var threshold = index.Stamp;
        index.Upsert("0xmoved", new OwnedDevice(InstanceA, LogicalB, "lock"));

        index.ReplaceAll(BaseOf(Device(LogicalA, Source(InstanceA, "0xmoved")), Device(LogicalB, Source(InstanceB, "0xhome"))), threshold);

        index.TryGet(InstanceA, "0xmoved", out var owned).Should().BeTrue();
        owned.LogicalDeviceId.Should().Be(LogicalB);
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
        index.TryGetSource(LogicalB, "0xmoved", out _).Should().BeTrue();
    }

    [Fact]
    public void An_upsert_equal_to_the_effective_owner_does_not_outlive_a_newer_base()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceA, "0xsame", type: "lock")));
        var stampBefore = index.Stamp;
        index.Upsert("0xsame", new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.Stamp.Should().Be(stampBefore, "a re-discovery that changes nothing writes nothing");

        index.ReplaceAll(BaseOf(Device(LogicalA, Source(InstanceA, "0xsame", type: "climate"))), stampBefore);

        index.TryGet(InstanceA, "0xsame", out var owned).Should().BeTrue();
        owned.DeviceType.Should().Be("climate");
    }

    [Fact]
    public void A_remove_of_an_unknown_source_does_not_hide_it_from_a_newer_base()
    {
        var index = new PluginDeviceOwnershipIndex();
        var threshold = index.Stamp;
        index.Remove(InstanceA, "0xlater");
        index.Stamp.Should().Be(threshold, "an absent key writes no tombstone");

        index.ReplaceAll(BaseOf(Device(LogicalA, Source(InstanceA, "0xlater"))), threshold);

        index.TryGet(InstanceA, "0xlater", out _).Should().BeTrue();
    }

    [Fact]
    public void A_local_type_change_is_visible_before_and_replaced_after_the_next_install()
    {
        var index = IndexWith(Device(LogicalA, Source(InstanceA, "0xsrc", type: "lock")));
        index.Upsert("0xsrc", new OwnedDevice(InstanceA, LogicalA, "climate"));
        index.TryGet(InstanceA, "0xsrc", out var before).Should().BeTrue();
        before.DeviceType.Should().Be("climate");

        index.ReplaceAll(BaseOf(Device(LogicalA, Source(InstanceA, "0xsrc", type: "light"))), index.Stamp);

        index.TryGet(InstanceA, "0xsrc", out var after).Should().BeTrue();
        after.DeviceType.Should().Be("light");
    }

    [Fact]
    public void Building_a_base_with_one_source_under_two_devices_is_refused()
    {
        var act = () => BaseOf(
            Device(LogicalA, Source(InstanceA, "0xdup")),
            Device(LogicalB, Source(InstanceA, "0xdup")));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("0xdup").And.Contain(LogicalA.ToString()).And.Contain(LogicalB.ToString());
    }

    [Fact]
    public async Task Writes_after_the_threshold_survive_installs_that_race_with_them()
    {
        const int Rounds = 500;
        const int Writers = 4;
        const int PerWriter = 8;

        for (var round = 0; round < Rounds; round++)
        {
            var index = new PluginDeviceOwnershipIndex();
            var removable = new List<(Guid Instance, string Id)>();
            var preDevices = new List<DeviceRecord>();
            for (var w = 0; w < Writers; w++)
            {
                var logical = Guid.NewGuid();
                var instance = Guid.NewGuid();
                var sources = Enumerable.Range(0, PerWriter).Select(i => Source(instance, $"r{w}-{i}")).ToArray();
                preDevices.Add(Device(logical, sources));
                removable.AddRange(sources.Select(s => (s.PluginInstanceId, s.ExternalId)));
            }
            var preBase = BaseOf([.. preDevices]);
            index.ReplaceAll(preBase, index.Stamp);

            var threshold = index.Stamp;
            var removed = new bool[removable.Count];
            var upserted = new ConcurrentBag<(string Id, OwnedDevice Owned)>();
            var start = new ManualResetEventSlim();
            var writing = 0;
            var writers = Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
            {
                start.Wait();
                for (var i = 0; i < PerWriter; i++)
                {
                    var slot = w * PerWriter + i;
                    var (instance, id) = removable[slot];
                    index.Remove(instance, id);
                    Volatile.Write(ref removed[slot], true);
                    var fresh = new OwnedDevice(Guid.NewGuid(), Guid.NewGuid(), "lock");
                    index.Upsert($"u{w}-{i}", fresh);
                    upserted.Add(($"u{w}-{i}", fresh));
                }
                Interlocked.Increment(ref writing);
            })).ToArray();

            var installers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                start.Wait();
                while (Volatile.Read(ref writing) < Writers)
                {
                    index.ReplaceAll(preBase, threshold);
                }
                index.ReplaceAll(preBase, threshold);
            })).ToArray();

            var reader = Task.Run(() =>
            {
                start.Wait();
                while (Volatile.Read(ref writing) < Writers)
                {
                    for (var slot = 0; slot < removable.Count; slot++)
                    {
                        var wasRemoved = Volatile.Read(ref removed[slot]);
                        var found = index.TryGet(removable[slot].Instance, removable[slot].Id, out _);
                        if (wasRemoved && found) return slot;
                    }
                }
                return -1;
            });

            start.Set();
            await Task.WhenAll(writers.Concat(installers));
            (await reader).Should().Be(-1, "a removed source never reappears under a base older than the removal");

            for (var slot = 0; slot < removable.Count; slot++)
            {
                index.TryGet(removable[slot].Instance, removable[slot].Id, out _).Should().BeFalse();
            }
            foreach (var (id, owned) in upserted)
            {
                index.TryGet(owned.PluginInstanceId, id, out var seen).Should().BeTrue();
                seen.Should().Be(owned);
            }
        }
    }
}
