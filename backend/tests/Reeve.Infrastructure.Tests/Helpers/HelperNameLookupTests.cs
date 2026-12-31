using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperNameLookupTests
{
    private static readonly Guid Kitchen = Guid.Parse("55555555-0000-0000-0000-00000000000a");
    private static readonly Guid Impostor = Guid.Parse("55555555-0000-0000-0000-00000000000b");
    private static readonly Guid Gone = Guid.Parse("55555555-0000-0000-0000-00000000000c");
    private static readonly Guid Standalone = Guid.Parse("55555555-0000-0000-0000-00000000000d");
    private static readonly Guid Attached = Guid.Parse("55555555-0000-0000-0000-00000000000e");
    private static readonly Guid Orphan = Guid.Parse("55555555-0000-0000-0000-00000000000f");

    private static HelperNameLookup Lookup(params (Guid Id, string Name)[] devices) => new(
        devices,
        [(Standalone, "vacation", null), (Attached, "armed", Kitchen), (Orphan, "orphan", Gone)]);

    private static HelperTarget Device(HelperNameLookup lookup, string segment) => lookup.Find(new HelperReference.Device(segment));

    private static HelperTarget Helper(HelperNameLookup lookup, string segment) => lookup.Find(new HelperReference.Standalone(segment));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_device_id_is_tried_before_a_device_name(bool upperCase)
    {
        var id = upperCase ? Kitchen.ToString("N").ToUpperInvariant() : Kitchen.ToString("N");
        var lookup = Lookup((Kitchen, "Kitchen"), (Impostor, id));

        Device(lookup, id).Should().Be(new HelperTarget.Found(Kitchen, Kitchen, ById: true));
        Device(lookup, "Kitchen").Should().Be(new HelperTarget.Found(Kitchen, Kitchen));
    }

    [Fact]
    public void A_segment_that_is_no_device_id_is_a_name()
    {
        var lookup = Lookup((Impostor, Gone.ToString("N")), (Kitchen, "Kitchen"), (Gone, "Twin"), (Attached, "Twin"));

        Device(lookup, Gone.ToString("N")).Should().Be(new HelperTarget.Found(Gone, Gone, ById: true));
        Device(Lookup((Impostor, Gone.ToString("N"))), Gone.ToString("N"))
            .Should().Be(new HelperTarget.Found(Impostor, Impostor));
        Device(lookup, "Twin").Should().BeOfType<HelperTarget.Several>();
    }

    [Theory]
    [InlineData("D")]
    [InlineData("B")]
    [InlineData(" N")]
    public void Only_32_hex_digits_are_an_id(string format)
    {
        var lookup = Lookup((Kitchen, "Kitchen"));
        var spelled = format == " N" ? " " + Kitchen.ToString("N") : Kitchen.ToString(format);

        Device(lookup, spelled).Should().BeOfType<HelperTarget.None>();
    }

    [Fact]
    public void A_helper_name_is_tried_before_a_helper_id()
    {
        var named = new HelperNameLookup([], [(Standalone, Attached.ToString("N"), null), (Attached, "other", null)]);

        Helper(named, Attached.ToString("N")).Should().Be(new HelperTarget.Found(Standalone, null));
        Helper(named, Standalone.ToString("N")).Should().Be(new HelperTarget.Found(Standalone, null, ById: true));
    }

    [Fact]
    public void A_helper_is_read_by_id_only_while_its_device_is_live()
    {
        var lookup = Lookup((Kitchen, "Kitchen"));

        Helper(lookup, Attached.ToString("N")).Should().Be(new HelperTarget.Found(Attached, Kitchen, ById: true));
        Helper(lookup, Orphan.ToString("N")).Should().BeOfType<HelperTarget.None>();
    }

    [Fact]
    public void The_devices_behind_a_reference_are_those_evaluation_would_read()
    {
        var lookup = Lookup((Kitchen, "Kitchen"), (Impostor, "Kitchen"));

        lookup.DevicesReadBy(new HelperReference.Device(Kitchen.ToString("N"))).Should().Equal(Kitchen);
        lookup.DevicesReadBy(new HelperReference.Device("Kitchen")).Should().BeEquivalentTo([Kitchen, Impostor]);
        lookup.DevicesReadBy(new HelperReference.Device("Nowhere")).Should().BeEmpty();
        lookup.DevicesReadBy(new HelperReference.Attached("Kitchen", "armed")).Should().BeEquivalentTo([Kitchen, Impostor]);
        lookup.DevicesReadBy(new HelperReference.Standalone(Attached.ToString("N"))).Should().Equal(Kitchen);
        lookup.DevicesReadBy(new HelperReference.Standalone(Standalone.ToString("N"))).Should().BeEmpty();
        lookup.DevicesReadBy(new HelperReference.Standalone("nowhere")).Should().BeEmpty();
    }

    [Fact]
    public void An_id_that_leads_nowhere_is_told_apart()
    {
        var lookup = Lookup((Kitchen, "Kitchen"));

        lookup.DevicesReadBy(new HelperReference.Device(Gone.ToString("N"))).Should().BeNull();
        lookup.DevicesReadBy(new HelperReference.Standalone(Gone.ToString("N"))).Should().BeNull();
        lookup.DevicesReadBy(new HelperReference.Standalone(Orphan.ToString("N"))).Should().BeNull();
    }
}
