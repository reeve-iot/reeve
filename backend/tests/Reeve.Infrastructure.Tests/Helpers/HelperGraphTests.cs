using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperGraphTests
{
    [Fact]
    public void Device_and_key_lookups_follow_names_and_keep_duplicate_device_names()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var helper = Guid.NewGuid();
        var devices = DeviceState.Load(
        [new DeviceRow(first, "Lamp", "Light", null, []), new DeviceRow(second, "Lamp", "Light", null, [])]);
        var state = HelperState.Load([new HelperRow(helper, "status", null)], [(helper, "device:Lamp:Light:state"), (helper, "deviceRaw:Lamp")]);

        var graph = HelperGraph.Build(state, devices);

        graph.DependentsOfDevice(first).Should().BeEquivalentTo([helper]);
        graph.DependentsOfDevice(second).Should().BeEquivalentTo([helper]);
        graph.DependentsOfDeviceName("Lamp").Should().BeEquivalentTo([helper]);
        graph.DependentsOfKey("deviceRaw:Lamp").Should().BeEquivalentTo([helper]);
        graph.DependentsOfDevice(Guid.NewGuid()).Should().BeEmpty();
    }

    [Fact]
    public void Attached_helper_uses_the_device_name_from_its_graph_generation()
    {
        var deviceId = Guid.NewGuid();
        var helperId = Guid.NewGuid();
        var device = DeviceState.Load([new DeviceRow(deviceId, "Galley", "Light", null, [])]);
        var helper = HelperState.Load([new HelperRow(helperId, "temperature", deviceId)], [(helperId, "device:Galley:Sensor:value"), (helperId, "now:minute")]);
        var graph = HelperGraph.Build(helper, device);

        graph.DependentsOfDevice(deviceId).Should().Contain(helperId);
        graph.DeviceNameOf(deviceId).Should().Be("Galley");
        graph.ClockDependents.Should().Contain(helperId);
    }

    [Fact]
    public void Renaming_a_device_closes_a_cycle_through_its_attached_helper()
    {
        var deviceId = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var other = Guid.NewGuid();
        var helpers = HelperState.Load(
            [new HelperRow(attached, "temperature", deviceId), new HelperRow(other, "outside", null)],
            [(attached, "device:Galley:Sensor:value"), (attached, "helper:outside"), (other, "helper:kitchen:temperature")]);

        var before = HelperGraph.Build(helpers, DeviceState.Load([new DeviceRow(deviceId, "Galley", "Light", null, [])]));
        var after = HelperGraph.Build(helpers, DeviceState.Load([new DeviceRow(deviceId, "kitchen", "Light", null, [])]));

        before.IsCycleMember(attached).Should().BeFalse();
        after.IsCycleMember(attached).Should().BeTrue();
        after.IsCycleMember(other).Should().BeTrue();
    }

    [Fact]
    public void Deleting_a_device_opens_the_cycle_through_its_attached_helper()
    {
        var deviceId = Guid.NewGuid();
        var attached = Guid.NewGuid();
        var other = Guid.NewGuid();
        var helpers = HelperState.Load(
            [new HelperRow(attached, "temperature", deviceId), new HelperRow(other, "outside", null)],
            [(attached, "device:Galley:Sensor:value"), (attached, "helper:outside"), (other, "helper:Galley:temperature")]);
        var withDevice = HelperGraph.Build(helpers, DeviceState.Load([new DeviceRow(deviceId, "Galley", "Light", null, [])]));
        var deleted = HelperGraph.Build(helpers, DeviceState.Load([]));

        withDevice.IsCycleMember(attached).Should().BeTrue();
        deleted.IsCycleMember(attached).Should().BeFalse();
        deleted.IsCycleMember(other).Should().BeFalse();
    }

    private static readonly Guid Owner = Guid.Parse("44444444-0000-0000-0000-000000000001");
    private static readonly Guid Twin = Guid.Parse("44444444-0000-0000-0000-000000000002");
    private static readonly Guid Armed = Guid.Parse("44444444-0000-0000-0000-000000000003");
    private static readonly Guid Vacation = Guid.Parse("44444444-0000-0000-0000-000000000004");
    private static readonly Guid Reader = Guid.Parse("44444444-0000-0000-0000-000000000005");

    private static HelperGraph Home(string[] deviceNames, bool armed = true, bool vacation = true)
    {
        var devices = DeviceState.Load(
            [.. deviceNames.Select((name, index) => new DeviceRow(index == 0 ? Owner : Twin, name, "Light", null, []))]);
        List<HelperRow> helpers = [new HelperRow(Reader, "reader", null)];
        if (armed) helpers.Add(new HelperRow(Armed, "armed", Owner));
        if (vacation) helpers.Add(new HelperRow(Vacation, "vacation", null));
        var reads = HelperState.Load(helpers, [(Reader, "helper:Porch:armed"), (Reader, "helper:vacation")]);
        return HelperGraph.Build(reads, devices);
    }

    public static TheoryData<string> Losses => ["renamed", "removed or merged away", "helper of the device removed", "standalone helper removed"];

    [Theory]
    [MemberData(nameof(Losses))]
    public void A_reader_of_a_helper_name_is_re_evaluated_when_the_name_is_lost_and_when_it_comes_back(string loss)
    {
        var whole = Home(["Porch"]);
        var lost = loss switch
        {
            "renamed" => Home(["Veranda"]),
            "removed or merged away" => Home([], armed: false),
            "helper of the device removed" => Home(["Porch"], armed: false),
            "standalone helper removed" => Home(["Porch"], vacation: false),
            _ => throw new ArgumentOutOfRangeException(nameof(loss), loss, null),
        };

        lost.DependentsResolvingDifferentlyThanIn(whole).Should().Contain(Reader);
        Home(["Porch"]).DependentsResolvingDifferentlyThanIn(lost).Should().Contain(Reader);
    }

    [Fact]
    public void A_second_device_of_the_name_changes_nothing_for_a_helper_only_one_of_them_has()
    {
        var whole = Home(["Porch"]);

        Home(["Porch", "Porch"]).DependentsResolvingDifferentlyThanIn(whole).Should().BeEmpty();
    }

    [Fact]
    public void A_reader_of_a_device_name_is_re_evaluated_when_a_twin_appears_and_when_it_leaves()
    {
        var reads = HelperState.Load([new HelperRow(Reader, "reader", null)], [(Reader, "device:Porch:Light:state")]);
        HelperGraph With(params DeviceRow[] rows) => HelperGraph.Build(reads, DeviceState.Load(rows));
        var one = With(new DeviceRow(Owner, "Porch", "Light", null, []));
        var two = With(new DeviceRow(Owner, "Porch", "Light", null, []), new DeviceRow(Twin, "Porch", "Light", null, []));

        two.DependentsResolvingDifferentlyThanIn(one).Should().Contain(Reader);
        one.DependentsResolvingDifferentlyThanIn(two).Should().Contain(Reader);
    }

    [Fact]
    public void A_graph_with_the_same_names_re_evaluates_nobody()
    {
        Home(["Porch"]).DependentsResolvingDifferentlyThanIn(Home(["Porch"])).Should().BeEmpty();
    }
    [Fact]
    public void A_reader_by_device_id_follows_the_device_and_no_rename_concerns_it()
    {
        var reads = HelperState.Load(
            [new HelperRow(Reader, "reader", null)], [(Reader, $"device:{Owner.ToString("N").ToUpperInvariant()}:light:isOn")]);
        HelperGraph With(string name) => HelperGraph.Build(reads, DeviceState.Load(
            [new DeviceRow(Owner, name, "Light", null, []), new DeviceRow(Twin, "Porch", "Light", null, [])]));
        var before = With("Porch");

        before.DependentsOfDevice(Owner).Should().BeEquivalentTo([Reader]);
        before.DependentsOfDevice(Twin).Should().BeEmpty();
        With("Veranda").DependentsResolvingDifferentlyThanIn(before).Should().BeEmpty();
        With("Veranda").DependentsOfDeviceName("Porch").Should().BeEmpty();
    }

    [Fact]
    public void A_reader_by_helper_id_is_a_dependent_of_that_helper()
    {
        var reads = HelperState.Load(
            [new HelperRow(Reader, "reader", null), new HelperRow(Armed, "armed", Owner)], [(Reader, $"helper:{Armed:N}")]);

        var graph = HelperGraph.Build(reads, DeviceState.Load([new DeviceRow(Owner, "Porch", "Light", null, [])]));

        graph.DependentsOfHelper(Armed).Should().BeEquivalentTo([Reader]);
        graph.DependentsOfHelper(Reader).Should().BeEmpty();
    }
}
