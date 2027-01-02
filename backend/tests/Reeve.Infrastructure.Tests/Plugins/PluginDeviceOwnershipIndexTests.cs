using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Configuration.Live;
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

    private readonly FakeDeviceView view = new();
    private readonly FakeTimeProvider time = new();
    private readonly CountedReloads devices = new(ConfigGroup.Devices);
    private readonly CountedReloads plugins = new(ConfigGroup.Plugins);
    private readonly PluginDeviceOwnershipIndex index;

    public PluginDeviceOwnershipIndexTests() => index = new PluginDeviceOwnershipIndex(view, [plugins, devices], time);

    private static SourceRow Source(Guid instance, string externalId, int priority = 0, string type = "lock") =>
        new(Guid.NewGuid(), instance, externalId, priority, type);

    private static DeviceRow Device(Guid id, params SourceRow[] sources) => new(id, "device", "Light", null, [.. sources]);

    private void Hold(params DeviceRow[] rows) => view.Set(DeviceState.Load(rows));

    [Fact]
    public void A_source_answers_its_owner_device_and_type()
    {
        Hold(Device(LogicalA, Source(InstanceA, "0xlock01")));

        index.TryGet(InstanceA, " 0xlock01 ", out var owned).Should().BeTrue();
        owned.Should().Be(new OwnedDevice(InstanceA, LogicalA, "lock"));
        index.TryGet(InstanceA, "0xdoesnotexist", out _).Should().BeFalse();
        index.TryGet(InstanceA, "", out _).Should().BeFalse();
    }

    [Fact]
    public void The_index_answers_from_the_newest_state()
    {
        Hold(Device(LogicalA, Source(InstanceA, "0xold")));

        Hold(Device(LogicalB, Source(InstanceA, "0xnew")));

        index.TryGet(InstanceA, "0xold", out _).Should().BeFalse();
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
        index.TryGet(InstanceA, "0xnew", out _).Should().BeTrue();
    }

    [Fact]
    public void Two_instances_reporting_one_external_id_resolve_to_their_own_owners()
    {
        Hold(
            Device(LogicalA, Source(InstanceA, "0xshared")),
            Device(LogicalB, Source(InstanceB, "0xshared", type: "light")));

        index.TryGet(InstanceA, "0xshared", out var a).Should().BeTrue();
        index.TryGet(InstanceB, "0xshared", out var b).Should().BeTrue();
        a.LogicalDeviceId.Should().Be(LogicalA);
        b.LogicalDeviceId.Should().Be(LogicalB);
        b.DeviceType.Should().Be("light");
    }

    [Fact]
    public void Multi_source_device_stays_reachable_by_id_until_its_last_source_detaches()
    {
        Hold(Device(LogicalA, Source(InstanceA, "0xsource-b")));
        index.TryGetByLogicalId(LogicalA, out _).Should().BeTrue("0xsource-b still feeds the device");

        Hold(Device(LogicalA));
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
    }

    [Fact]
    public void TryGetByLogicalId_answers_the_highest_priority_source()
    {
        Hold(Device(LogicalA,
            Source(InstanceB, "0xsecondary", priority: 1, type: "light"),
            Source(InstanceA, "0xprimary", priority: 0, type: "lock"),
            Source(InstanceA, "0xthird", priority: 2, type: "switch")));

        index.TryGetByLogicalId(LogicalA, out var owned).Should().BeTrue();
        owned.Should().Be(new OwnedDevice(InstanceA, LogicalA, "lock"));
    }

    [Fact]
    public void Reverse_lookups_do_not_allocate()
    {
        Hold(Device(LogicalA, Source(InstanceA, "0xprimary")));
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
        Hold(Device(LogicalA,
            Source(InstanceB, "0xa", type: "light"),
            Source(InstanceA, "0xz", type: "lock")));
        index.TryGetByLogicalId(LogicalA, out var first).Should().BeTrue();
        first.PluginInstanceId.Should().Be(InstanceA);

        Hold(Device(LogicalA,
            Source(InstanceA, "0xb", type: "light"),
            Source(InstanceA, "0xa", type: "lock")));
        index.TryGetByLogicalId(LogicalA, out var second).Should().BeTrue();
        second.DeviceType.Should().Be("lock");
    }

    [Fact]
    public void TryGetSource_answers_that_devices_source_with_that_external_id()
    {
        Hold(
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
        Hold(Device(LogicalA,
            Source(InstanceB, "0xboth", priority: 0, type: "light"),
            Source(InstanceA, "0xboth", priority: 0, type: "lock")));

        index.TryGetSource(LogicalA, "0xboth", out var owned).Should().BeTrue();
        owned.PluginInstanceId.Should().Be(InstanceA);
    }

    [Fact]
    public void One_source_under_two_devices_is_refused()
    {
        var act = () => Hold(
            Device(LogicalA, Source(InstanceA, "0xdup")),
            Device(LogicalB, Source(InstanceA, "0xdup")));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("0xdup").And.Contain(LogicalA.ToString()).And.Contain(LogicalB.ToString());
    }

    [Fact]
    public void An_unknown_source_asks_for_one_reload_of_the_devices_and_not_for_one_per_report()
    {
        for (var report = 0; report < 10; report++)
        {
            index.TryGetSource(LogicalA, $"0xnew-{report}", out _).Should().BeFalse();
        }

        devices.Asked.Should().Be(1);
        plugins.Asked.Should().Be(0);
    }

    [Fact]
    public void An_unknown_source_asks_again_five_seconds_after_the_last_reload()
    {
        index.TryGetSource(LogicalA, "0xnew", out _);

        time.Advance(TimeSpan.FromSeconds(4.9));
        index.TryGetSource(LogicalA, "0xnew", out _);
        devices.Asked.Should().Be(1);

        time.Advance(TimeSpan.FromSeconds(0.1));
        index.TryGetSource(LogicalA, "0xnew", out _);
        devices.Asked.Should().Be(2);
    }

    [Fact]
    public void A_device_no_state_has_asks_for_a_reload_but_a_known_device_without_a_source_does_not()
    {
        Hold(Device(LogicalA));

        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
        devices.Asked.Should().Be(0);

        index.TryGetByLogicalId(LogicalB, out _).Should().BeFalse();
        devices.Asked.Should().Be(1);
    }

    [Fact]
    public void A_source_of_another_instance_asks_for_nothing()
    {
        Hold(Device(LogicalA, Source(InstanceB, "0xother")));

        index.TryGet(InstanceA, "0xother", out _).Should().BeFalse();
        index.TryGetSource(LogicalA, "0xother", out _).Should().BeTrue();

        devices.Asked.Should().Be(0);
    }

    [Fact]
    public void A_replica_without_a_device_state_knows_no_source()
    {
        view.Set(null);

        index.TryGet(InstanceA, "0xany", out _).Should().BeFalse();
        index.TryGetSource(LogicalA, "0xany", out _).Should().BeFalse();
        index.TryGetByLogicalId(LogicalA, out _).Should().BeFalse();
    }

    private sealed class CountedReloads(ConfigGroup group) : IConfigSnapshot
    {
        public int Asked { get; private set; }

        public ConfigGroup Group => group;

        public ConfigSnapshotStatus Status { get; } = new(true, 0, null, null);

        public Task ReloadAsync(CancellationToken cancellationToken)
        {
            Asked++;
            return Task.CompletedTask;
        }

        public Task ReloadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken) => ReloadAsync(cancellationToken);
    }
}
