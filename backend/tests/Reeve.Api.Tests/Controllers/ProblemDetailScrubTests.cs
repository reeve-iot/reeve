using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Reeve.Api.Controllers;

namespace Reeve.Api.Tests.Controllers;

public sealed class ProblemDetailScrubTests
{
    [Theory]
    [InlineData("Room name cannot be empty. (Parameter 'name')", "Room name cannot be empty.")]
    [InlineData("Value out of range (Parameter 'pageSize')", "Value out of range")]
    [InlineData("Plain validation message, no parameter suffix", "Plain validation message, no parameter suffix")]
    [InlineData("", "")]
    public void Strips_only_the_argument_parameter_suffix(string detail, string expected)
    {
        Probe.Problem(400, detail).Detail.Should().Be(expected);
        Probe.ProblemWithCode(400, "ERR", detail).Detail.Should().Be(expected);
    }

    [Fact]
    public void Preserves_status_and_error_code()
    {
        Probe.Problem(409, "x").Status.Should().Be(409);

        var problem = Probe.ProblemWithCode(422, "MY_CODE", "bad (Parameter 'y')");
        problem.Status.Should().Be(422);
        problem.Extensions["errorCode"].Should().Be("MY_CODE");
        problem.Detail.Should().Be("bad");
    }

    private sealed class Probe : ReeveControllerBase
    {
        public static ProblemDetails Problem(int status, string detail) => CreateProblem(status, detail);

        public static ProblemDetails ProblemWithCode(int status, string code, string detail)
            => CreateProblemWithCode(status, code, detail);
    }
}
