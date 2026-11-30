using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Devices;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class RawPropertyKeysTests
{
    private static readonly string[] Controllable = ["light.isOn"];

    private static readonly CanonicalUnmappedProperty[] Unmapped =
    [
        new("vendor_mode", UnmappedPropertyValueType.String, "eco", Writable: true),
        new("vendor_firmware", UnmappedPropertyValueType.String, "1.2.3", Writable: false),
    ];

    [Theory]
    [InlineData("vendor_mode", true)]
    [InlineData("light.isOn", true)]
    [InlineData("LIGHT.ISON", true)]
    [InlineData("vendor_firmware", false)]
    [InlineData("vendor_undeclared", false)]
    [InlineData("VENDOR_MODE", false)]
    public void A_key_is_writable_when_it_is_a_controllable_capability_or_a_writable_unmapped_property(string key, bool writable)
    {
        RawPropertyKeys.Unsupported([key], Controllable, Unmapped).Should().HaveCount(writable ? 0 : 1);
    }

    [Fact]
    public void Writable_keys_are_none_when_the_device_has_no_controllable_capability_and_no_writable_unmapped_property()
    {
        RawPropertyKeys.AnyWritable([], [Unmapped[1]]).Should().BeFalse();
        RawPropertyKeys.AnyWritable([], Unmapped).Should().BeTrue();
        RawPropertyKeys.AnyWritable(Controllable, null).Should().BeTrue();
    }
}
