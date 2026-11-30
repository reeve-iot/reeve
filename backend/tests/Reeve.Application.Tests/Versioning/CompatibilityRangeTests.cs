using AwesomeAssertions;
using Reeve.Application.Versioning;
using Xunit;

namespace Reeve.Application.Tests.Versioning;

public class CompatibilityRangeTests
{
    private static SemVer V(string s)
    {
        SemVer.TryParse(s, out var v).Should().BeTrue();
        return v;
    }

    [Fact]
    public void Unconstrained_includes_everything()
    {
        var range = CompatibilityRange.Parse(null, null);
        range.IsConstrained.Should().BeFalse();
        range.Includes(V("0.0.1")).Should().BeTrue();
        range.Includes(V("99.0.0")).Should().BeTrue();
    }

    [Fact]
    public void Min_is_inclusive_max_is_exclusive()
    {
        var range = CompatibilityRange.Parse("1.0.0", "2.0.0");
        range.IsConstrained.Should().BeTrue();
        range.Includes(V("1.0.0")).Should().BeTrue("min is inclusive");
        range.Includes(V("1.9.9")).Should().BeTrue();
        range.Includes(V("2.0.0")).Should().BeFalse("max is exclusive");
        range.Includes(V("0.9.0")).Should().BeFalse();
        range.Includes(V("2.1.0")).Should().BeFalse();
    }

    [Fact]
    public void Only_min_bound()
    {
        var range = CompatibilityRange.Parse("1.5.0", null);
        range.Includes(V("1.4.0")).Should().BeFalse();
        range.Includes(V("1.5.0")).Should().BeTrue();
        range.Includes(V("3.0.0")).Should().BeTrue();
    }

    [Fact]
    public void Unparseable_bound_becomes_unconstrained_side()
    {
        var range = CompatibilityRange.Parse("garbage", "2.0.0");
        range.MinInclusive.Should().BeNull();
        range.Includes(V("0.1.0")).Should().BeTrue();
        range.Includes(V("2.0.0")).Should().BeFalse();
    }
}
