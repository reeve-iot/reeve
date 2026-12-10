using System.Collections.Generic;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class SubmittedDeploymentParameterOrderTests
{
    [Fact]
    public void Submitted_parameters_are_handed_over_in_key_order()
    {
        var submitted = new Dictionary<string, string?> { ["port"] = "5540", ["host"] = "a", ["token"] = null };

        var canonical = WorkloadDeploymentParameters.CanonicalDeploymentParameters(submitted);

        canonical!.Keys.Should().Equal("host", "port", "token");
    }

    [Fact]
    public void The_same_parameters_submitted_in_another_order_are_handed_over_the_same_way()
    {
        var first = WorkloadDeploymentParameters.CanonicalDeploymentParameters(
            new Dictionary<string, string?> { ["port"] = "5540", ["host"] = "a" });
        var second = WorkloadDeploymentParameters.CanonicalDeploymentParameters(
            new Dictionary<string, string?> { ["host"] = "a", ["port"] = "5540" });

        second.Should().Equal(first);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void No_parameters_submitted_is_no_parameters_carried(bool empty)
        => WorkloadDeploymentParameters
            .CanonicalDeploymentParameters(empty ? new Dictionary<string, string?>() : null)
            .Should().BeNull();
}
