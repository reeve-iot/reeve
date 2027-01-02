using AwesomeAssertions;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Helpers.Reconciling;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperGraphTests
{
    private static readonly Guid Owner = Guid.Parse("44444444-0000-0000-0000-000000000001");
    private static readonly Guid Twin = Guid.Parse("44444444-0000-0000-0000-000000000002");
    private static readonly Guid Armed = Guid.Parse("44444444-0000-0000-0000-000000000003");
    private static readonly Guid Vacation = Guid.Parse("44444444-0000-0000-0000-000000000004");
    private static readonly Guid Reader = Guid.Parse("44444444-0000-0000-0000-000000000005");

    private static DeviceState Devices(params (Guid Id, string Name)[] devices) =>
        DeviceState.Load([.. devices.Select(device => new DeviceRow(device.Id, device.Name, "Light", null, []))]);

    private static HelperGraph Home(string ownerName, bool device = true, bool armed = true, bool vacation = true)
    {
        var devices = device ? Devices((Owner, ownerName)) : Devices();
        List<HelperRow> helpers = [new HelperRow(Reader, "reader", null)];
        if (armed) helpers.Add(new HelperRow(Armed, "armed", Owner));
        if (vacation) helpers.Add(new HelperRow(Vacation, "vacation", null));
        var reads = HelperState.Load(helpers, [(Reader, $"helper:{Armed:N}"), (Reader, "helper:vacation")]);
        return HelperGraph.Build(reads, devices);
    }

    [Fact]
    public void A_device_id_in_a_key_follows_the_device_whatever_it_is_called()
    {
        var helper = Guid.NewGuid();
        var state = HelperState.Load(
            [new HelperRow(helper, "status", null)],
            [(helper, $"device:{Owner.ToString("N").ToUpperInvariant()}:light:isOn"), (helper, "now:minute")]);
        var graph = HelperGraph.Build(state, Devices((Owner, "Lamp"), (Twin, "Lamp")));

        graph.DependentsOfDevice(Owner).Should().BeEquivalentTo([helper]);
        graph.DependentsOfDevice(Twin).Should().BeEmpty();
        graph.ClockDependents.Should().Contain(helper);
        HelperGraph.Build(state, Devices((Owner, "Veranda"))).DependentsResolvingDifferentlyThanIn(graph).Should().BeEmpty();
    }

    [Fact]
    public void A_name_left_in_a_key_leads_nowhere()
    {
        var helper = Guid.NewGuid();
        var state = HelperState.Load(
            [new HelperRow(helper, "status", null)], [(helper, "device:Lamp:light:isOn"), (helper, "helper:Lamp:armed")]);
        var graph = HelperGraph.Build(state, Devices((Owner, "Lamp")));

        graph.DependentsOfDevice(Owner).Should().BeEmpty();
        graph.DependentsResolvingDifferentlyThanIn(HelperGraph.Build(state, Devices())).Should().BeEmpty();
    }

    public static TheoryData<string> Losses => ["device removed", "helper of the device removed", "standalone helper removed"];

    [Theory]
    [MemberData(nameof(Losses))]
    public void A_reader_is_re_evaluated_when_what_it_reads_goes_and_when_it_comes_back(string loss)
    {
        var whole = Home("Porch");
        var lost = loss switch
        {
            "device removed" => Home("Porch", device: false),
            "helper of the device removed" => Home("Porch", armed: false),
            "standalone helper removed" => Home("Porch", vacation: false),
            _ => throw new ArgumentOutOfRangeException(nameof(loss), loss, null),
        };

        lost.DependentsResolvingDifferentlyThanIn(whole).Should().Contain(Reader);
        Home("Porch").DependentsResolvingDifferentlyThanIn(lost).Should().Contain(Reader);
    }

    [Fact]
    public void A_renamed_device_re_evaluates_nobody()
    {
        Home("Veranda").DependentsResolvingDifferentlyThanIn(Home("Porch")).Should().BeEmpty();
    }

    [Fact]
    public void A_reader_by_helper_id_is_a_dependent_of_that_helper()
    {
        var graph = Home("Porch");

        graph.DependentsOfHelper(Armed).Should().BeEquivalentTo([Reader]);
        graph.DependentsOfHelper(Vacation).Should().BeEquivalentTo([Reader]);
        graph.DependentsOfHelper(Reader).Should().BeEmpty();
    }

    [Fact]
    public void Deleting_a_helper_of_a_device_opens_the_cycle_through_it()
    {
        var helpers = HelperState.Load(
            [new HelperRow(Armed, "armed", Owner), new HelperRow(Reader, "reader", null)],
            [(Armed, "helper:reader"), (Reader, $"helper:{Armed:N}")]);
        var whole = HelperGraph.Build(helpers, Devices((Owner, "Porch")));
        var deleted = HelperGraph.Build(
            HelperState.Load([new HelperRow(Reader, "reader", null)], [(Reader, $"helper:{Armed:N}")]), Devices());

        whole.IsCycleMember(Armed).Should().BeTrue();
        whole.IsCycleMember(Reader).Should().BeTrue();
        deleted.IsCycleMember(Reader).Should().BeFalse();
    }
}
