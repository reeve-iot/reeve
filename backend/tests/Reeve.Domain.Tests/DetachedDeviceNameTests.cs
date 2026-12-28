using AwesomeAssertions;
using Reeve.Domain.Entities;
using Xunit;

namespace Reeve.Domain.Tests;

public sealed class DetachedDeviceNameTests
{
    private const string Suffix = " (detached)";
    private const string Pair = "\U0001F600";

    [Fact]
    public void A_detached_device_is_named_after_the_one_it_left_within_the_column()
    {
        var room = LogicalDevice.MaxFriendlyNameLength - Suffix.Length;

        LogicalDevice.DetachedName("Lamp").Should().Be("Lamp" + Suffix);
        LogicalDevice.DetachedName(new string('a', LogicalDevice.MaxFriendlyNameLength)).Should().Be(new string('a', room) + Suffix);
        LogicalDevice.DetachedName(new string('a', room - 1) + Pair).Should().Be(new string('a', room - 1) + Suffix);
    }
}
