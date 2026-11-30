using AwesomeAssertions;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class DeviceModelReferenceTests
{
    [Fact]
    public void Overlong_references_remain_bounded_stable_and_distinct()
    {
        var first = DeviceModelReference.Bound(new string('x', 300) + "a");
        var second = DeviceModelReference.Bound(new string('x', 300) + "b");

        first.Should().HaveLength(256);
        DeviceModelReference.Bound(new string('x', 300) + "a").Should().Be(first);
        second.Should().HaveLength(256).And.NotBe(first);
    }

    [Fact]
    public void Bound_preserves_a_surrogate_pair_at_the_truncation_boundary()
    {
        var reference = "node:" + new string('n', 185) + "\U0001F600" + new string('y', 100);

        var bounded = DeviceModelReference.Bound(reference);

        bounded.Should().HaveLength(255);
        new System.Text.UTF8Encoding(false, true).GetBytes(bounded).Should().NotBeEmpty();
        DeviceModelReference.Bound(bounded).Should().Be(bounded);
    }

    [Fact]
    public void Bound_keeps_a_reference_at_the_limit_unchanged()
    {
        var reference = new string('x', 256);

        DeviceModelReference.Bound(reference).Should().Be(reference);
    }
}
