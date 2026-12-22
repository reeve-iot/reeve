using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Orleans;
using Reeve.Api.Controllers;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Maintenance;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class SecretReferencesControllerTests
{
    [Fact]
    public async Task A_refresh_that_ran_is_accepted() =>
        (await RefreshAsync(new StepRun.Completed("1 plugin restarted"))).Should().BeOfType<AcceptedResult>();

    [Fact]
    public async Task A_refresh_that_failed_answers_503_with_the_reason()
    {
        var answer = (await RefreshAsync(new StepRun.Failed("No replica answered."))).Should().BeOfType<ObjectResult>().Subject;

        answer.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
        answer.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be("No replica answered.");
    }

    private static Task<IActionResult> RefreshAsync(StepRun run)
    {
        var maintenance = Substitute.For<IMaintenanceGrain>();
        maintenance.RunNowAsync("secret-references").Returns(run);
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.GetGrain<IMaintenanceGrain>(0).Returns(maintenance);
        return new SecretReferencesController(cluster).Refresh();
    }
}
