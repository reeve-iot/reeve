using AwesomeAssertions;
using Reeve.Adapters.Protocol.Session;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Tests.Plugins.Workloads;

public sealed class WorkloadProtocolPolicyTests
{
    [Fact]
    public void Backend_range_is_the_servers_own_pair_not_a_clients()
    {
        WorkloadProtocolPolicy.BackendRange.Version.Should().Be("1");
        WorkloadProtocolPolicy.BackendRange.MinSupported.Should().Be("1");
    }

    [Fact]
    public void Identical_ranges_overlap()
    {
        WorkloadProtocolPolicy.IsCompatibleWithBackend(new ProtocolRange("1", "1")).Should().BeTrue();
    }

    [Theory]
    [InlineData("2", "1", "1", "1", true)]
    [InlineData("2", "2", "1", "1", false)]
    [InlineData("1", "1", "2", "2", false)]
    [InlineData("3", "1", "2", "2", true)]
    [InlineData("1", "1", "2", "1", true)]
    [InlineData("2", "1", "3", "2", true)]
    public void Overlap_formula_is_bidirectional(string mVer, string mMin, string sVer, string sMin, bool expected)
    {
        var module = new ProtocolRange(mVer, mMin);
        var sidecar = new ProtocolRange(sVer, sMin);

        WorkloadProtocolPolicy.IsCompatible(module, sidecar).Should().Be(expected);
    }

    [Theory]
    [InlineData("", "1")]
    [InlineData("1", "")]
    [InlineData("abc", "1")]
    [InlineData("1", "x")]
    public void Unparseable_or_blank_version_fails_closed(string sVer, string sMin)
    {
        WorkloadProtocolPolicy.IsCompatibleWithBackend(new ProtocolRange(sVer, sMin)).Should().BeFalse();
    }

    [Theory]
    [InlineData("x", "1", "1", "0")]
    [InlineData("1", "x", "1", "0")]
    [InlineData("1", "0", "x", "1")]
    [InlineData("1", "0", "1", "x")]
    [InlineData("1", "-1", "1", "1")]
    [InlineData("1", "1", "1", "-1")]
    public void Any_unreadable_or_negative_field_on_either_side_fails_closed(
        string mVer, string mMin, string sVer, string sMin)
    {
        WorkloadProtocolPolicy.IsCompatible(new ProtocolRange(mVer, mMin), new ProtocolRange(sVer, sMin))
            .Should().BeFalse();
    }
}
