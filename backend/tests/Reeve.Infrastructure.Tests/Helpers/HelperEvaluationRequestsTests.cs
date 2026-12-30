using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Helpers;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperEvaluationRequestsTests
{
    private static readonly DateTimeOffset LateReport = new(2026, 12, 30, 10, 0, 0, TimeSpan.Zero);

    private readonly Guid helper = Guid.NewGuid();
    private readonly Guid input = Guid.NewGuid();
    private readonly IBackendCluster cluster = Substitute.For<IBackendCluster>();
    private readonly IHelperGrain grain = Substitute.For<IHelperGrain>();
    private readonly ILogger<HelperEvaluationRequests> logger = Substitute.For<ILogger<HelperEvaluationRequests>>();

    public HelperEvaluationRequestsTests()
    {
        cluster.Grains.GetGrain<IHelperGrain>(helper).Returns(grain);
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
    }

    [Fact]
    public async Task A_request_reaches_the_grain_of_the_helper()
    {
        (await new HelperEvaluationRequests(cluster, logger).RequestAsync(helper, new ChangedHelperInput(input, LateReport))).Should().BeTrue();

        await grain.Received(1).InputsChangedAsync(input, LateReport);
    }

    [Fact]
    public async Task A_request_before_the_silo_is_open_does_nothing()
    {
        (await new HelperEvaluationRequests(new BackendClusterGate(), logger).RequestAsync(helper)).Should().BeFalse();

        Logged().Should().Be(0);
    }

    [Fact]
    public async Task A_grain_that_does_not_answer_does_not_fail_the_caller()
    {
        grain.InputsChangedAsync().ThrowsAsync(new TimeoutException("gone"));

        (await new HelperEvaluationRequests(cluster, logger).RequestAsync(helper)).Should().BeFalse();

        Logged().Should().Be(1);
    }

    private int Logged() => logger.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ILogger.Log));
}
