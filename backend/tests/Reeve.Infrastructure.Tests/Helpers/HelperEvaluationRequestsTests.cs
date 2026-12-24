using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationRequestsTests
{
    private readonly Guid helper = Guid.NewGuid();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IHelperEvaluationGrain grain = Substitute.For<IHelperEvaluationGrain>();
    private readonly ILogger<HelperEvaluationRequests> logger = Substitute.For<ILogger<HelperEvaluationRequests>>();

    public HelperEvaluationRequestsTests()
    {
        cluster.Grains.GetGrain<IHelperEvaluationGrain>(helper).Returns(grain);
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
    }

    [Fact]
    public void A_request_reaches_the_grain_of_the_helper()
    {
        new HelperEvaluationRequests(cluster, logger).Request(helper);

        grain.Received(1).InputsChangedAsync();
    }

    [Fact]
    public void A_request_before_the_silo_is_open_does_nothing()
    {
        var request = () => new HelperEvaluationRequests(new BackendClusterGate(), logger).Request(helper);

        request.Should().NotThrow();
        Logged().Should().Be(0);
    }

    [Fact]
    public void A_grain_that_does_not_answer_does_not_fail_the_caller()
    {
        grain.InputsChangedAsync().ThrowsAsync(new TimeoutException("gone"));

        var request = () => new HelperEvaluationRequests(cluster, logger).Request(helper);

        request.Should().NotThrow();
        Logged().Should().Be(1);
    }

    private int Logged() => logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log));
}
