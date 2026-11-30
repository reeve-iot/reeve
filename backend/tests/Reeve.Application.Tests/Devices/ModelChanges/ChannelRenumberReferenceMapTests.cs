using AwesomeAssertions;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Application.Tests.Devices.ModelChanges;

public sealed class ChannelRenumberReferenceMapTests
{
    private const string Outlet = "outlet.channels";
    private static readonly Guid Device = Guid.Parse("00000000-0000-0000-0000-0000000000d1");

    private static CapabilityAvailabilityDescriptor Declares(params int[] numbers) => new(DeviceType.Outlet,
    [
        new CapabilityAvailability(Outlet, CapabilityKind.Channel, true, "Channels")
        {
            Channels = numbers.Select(number => new ChannelDeclaration(number, null, $"Ch {number}")).ToArray(),
        },
    ]);

    private static IReadOnlyDictionary<ChannelRenumberKey, int?> Map(params (int Old, int? New)[] entries) =>
        entries.ToDictionary(entry => new ChannelRenumberKey(Outlet, entry.Old), entry => entry.New);

    private static ChannelRenumberReferenceMap For(IReadOnlyDictionary<ChannelRenumberKey, int?> renumbered, params CapabilityAvailabilityDescriptor[] sources) =>
        new(Device, renumbered, sources);

    [Fact]
    public void A_key_on_the_vacated_channel_moves_to_the_new_number_on_the_same_device()
    {
        For(Map((3, 4)), Declares(1, 4)).MapDeviceKey(Device, "outlet.channels[3].isOn").Should().Be((Device, "outlet.channels[4].isOn"));
    }

    [Fact]
    public void A_key_another_source_still_declares_stays_where_it_is()
    {
        For(Map((3, 4)), Declares(1, 4), Declares(3)).MapDeviceKey(Device, "outlet.channels[3].isOn").Should().BeNull();
    }

    [Theory]
    [InlineData("outlet.channels[1].isOn")]
    [InlineData("outlet.isOn")]
    [InlineData("not a key")]
    public void A_key_the_renumber_does_not_name_stays_where_it_is(string key)
    {
        For(Map((3, 4)), Declares(1, 4)).MapDeviceKey(Device, key).Should().BeNull();
    }

    [Fact]
    public void A_removed_channel_has_no_new_number_so_nothing_moves()
    {
        For(Map((3, null)), Declares(1)).MapDeviceKey(Device, "outlet.channels[3].isOn").Should().BeNull();
    }

    [Fact]
    public void A_swap_reuses_numbers_so_nothing_moves()
    {
        var swap = For(Map((1, 2), (2, 1)), Declares(1, 2));

        swap.MapDeviceKey(Device, "outlet.channels[1].isOn").Should().BeNull();
        swap.MapDeviceKey(Device, "outlet.channels[2].isOn").Should().BeNull();
    }

    [Fact]
    public void A_channel_the_new_description_does_not_declare_is_not_a_move_target()
    {
        For(Map((3, 4)), Declares(1)).MapDeviceKey(Device, "outlet.channels[3].isOn").Should().BeNull();
    }

    [Fact]
    public void Another_device_and_a_bare_device_reference_never_move()
    {
        var map = For(Map((3, 4)), Declares(1, 4));

        map.MapDeviceKey(Guid.NewGuid(), "outlet.channels[3].isOn").Should().BeNull();
        map.MapDevice(Device).Should().BeNull("a renumber never changes the device");
    }
}
