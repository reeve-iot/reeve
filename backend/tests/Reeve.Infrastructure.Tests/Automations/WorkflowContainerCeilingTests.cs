using AwesomeAssertions;
using Reeve.Infrastructure.Configuration;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowContainerCeilingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(86_401)]
    public void A_ceiling_outside_the_range_is_refused_by_the_option_itself(int seconds)
    {
        var build = () => new WorkflowEngineOptions
        {
            ContainerTimeoutSeconds = seconds
        };

        build.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*Workflow:Engine:ContainerTimeoutSeconds*");
    }
}
