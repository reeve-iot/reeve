using AwesomeAssertions;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperNameLookupTests
{
    private static readonly Guid Kitchen = Guid.Parse("55555555-0000-0000-0000-00000000000a");
    private static readonly Guid Gone = Guid.Parse("55555555-0000-0000-0000-00000000000c");
    private static readonly Guid Standalone = Guid.Parse("55555555-0000-0000-0000-00000000000d");
    private static readonly Guid Attached = Guid.Parse("55555555-0000-0000-0000-00000000000e");
    private static readonly Guid Orphan = Guid.Parse("55555555-0000-0000-0000-00000000000f");

    private static HelperNameLookup Lookup() => new(
        [Kitchen],
        [(Standalone, "vacation", null), (Attached, "armed", Kitchen), (Orphan, "orphan", Gone)]);

    private static HelperTarget Helper(HelperNameLookup lookup, string segment) => lookup.Find(new HelperReference.Helper(segment));

    [Theory]
    [InlineData("device:{0}:light:isOn")]
    [InlineData("deviceRaw:{0}")]
    public void A_device_id_in_a_key_is_a_device_reference(string template)
    {
        var key = string.Format(
            System.Globalization.CultureInfo.InvariantCulture, template, Kitchen.ToString("N").ToUpperInvariant());

        HelperReference.Of(key).Should().Be(new HelperReference.Device(Kitchen));
    }

    [Theory]
    [InlineData("device:Kitchen:light:isOn", "Kitchen", null)]
    [InlineData("helper:Kitchen:armed", "Kitchen", "armed")]
    public void A_name_in_a_key_leads_nowhere(string key, string device, string? helper)
    {
        var reference = HelperReference.Of(key);

        reference.Should().Be(new HelperReference.DeviceName(device, helper));
        Lookup().Find(reference!).Should().BeOfType<HelperTarget.None>();
        Lookup().DevicesReadBy(reference!).Should().BeEmpty();
    }

    [Theory]
    [InlineData("D")]
    [InlineData("B")]
    [InlineData(" N")]
    public void Only_32_hex_digits_are_an_id(string format)
    {
        var spelled = format == " N" ? " " + Kitchen.ToString("N") : Kitchen.ToString(format);

        HelperReference.Of($"device:{spelled}").Should().BeOfType<HelperReference.DeviceName>();
    }

    [Fact]
    public void A_helper_name_is_tried_before_a_helper_id()
    {
        var named = new HelperNameLookup([], [(Standalone, Attached.ToString("N"), null), (Attached, "other", null)]);

        Helper(named, Attached.ToString("N")).Should().Be(new HelperTarget.Found(Standalone, null));
        Helper(named, Standalone.ToString("N")).Should().Be(new HelperTarget.Found(Standalone, null));
    }

    [Fact]
    public void A_helper_is_read_by_id_only_while_its_device_is_live()
    {
        var lookup = Lookup();

        Helper(lookup, Attached.ToString("N")).Should().Be(new HelperTarget.Found(Attached, Kitchen));
        Helper(lookup, Orphan.ToString("N")).Should().BeOfType<HelperTarget.None>();
    }

    [Fact]
    public void The_devices_behind_a_reference_are_those_evaluation_would_read()
    {
        var lookup = Lookup();

        lookup.DevicesReadBy(new HelperReference.Device(Kitchen)).Should().Equal(Kitchen);
        lookup.DevicesReadBy(new HelperReference.Helper(Attached.ToString("N"))).Should().Equal(Kitchen);
        lookup.DevicesReadBy(new HelperReference.Helper(Standalone.ToString("N"))).Should().BeEmpty();
        lookup.DevicesReadBy(new HelperReference.Helper("nowhere")).Should().BeEmpty();
    }

    [Fact]
    public void An_id_that_leads_nowhere_is_told_apart()
    {
        var lookup = Lookup();

        lookup.DevicesReadBy(new HelperReference.Device(Gone)).Should().BeNull();
        lookup.DevicesReadBy(new HelperReference.Helper(Gone.ToString("N"))).Should().BeNull();
        lookup.DevicesReadBy(new HelperReference.Helper(Orphan.ToString("N"))).Should().BeNull();
    }
}
