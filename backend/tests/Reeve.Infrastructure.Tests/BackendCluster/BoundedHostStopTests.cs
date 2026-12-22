using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Infrastructure.BackendCluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class BoundedHostStopTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(20);

    private readonly IHost host = Substitute.For<IHost>();

    [Fact]
    public async Task A_host_that_stops_is_waited_for()
    {
        host.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        (await BoundedHostStop.StopAsync(host, TimeSpan.FromMinutes(1), Short, CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task A_host_that_ignores_its_token_is_given_up()
    {
        var token = CancellationToken.None;
        host.StopAsync(Arg.Do<CancellationToken>(given => token = given)).Returns(new TaskCompletionSource().Task);

        (await BoundedHostStop.StopAsync(host, Short, Short, CancellationToken.None)).Should().BeFalse();
        token.CanBeCanceled.Should().BeTrue();
    }

    [Fact]
    public async Task A_stop_that_fails_in_time_is_reported_to_the_caller()
    {
        host.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new InvalidOperationException("no")));

        await FluentActions.Awaiting(() => BoundedHostStop.StopAsync(host, TimeSpan.FromMinutes(1), Short, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_host_is_given_up_when_the_time_of_the_whole_stop_is_spent()
    {
        host.StopAsync(Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource().Task);

        (await BoundedHostStop.StopAsync(host, TimeSpan.FromMinutes(1), Short, new CancellationToken(true))).Should().BeFalse();
    }
}
