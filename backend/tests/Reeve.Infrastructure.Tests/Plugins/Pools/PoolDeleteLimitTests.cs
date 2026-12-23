using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolDeleteLimitTests
{
    private readonly FakeTimeProvider clock = new();

    [Fact]
    public void A_limit_that_runs_out_while_the_caller_waits_is_expired_and_cancels_the_token()
    {
        using var bound = new PoolDeleteLimit(clock).Start(CancellationToken.None);

        clock.Advance(PoolDeleteLimit.Span);

        bound.Token.IsCancellationRequested.Should().BeTrue();
        bound.Expired.Should().BeTrue();
    }

    [Fact]
    public void A_caller_that_cancels_and_a_limit_that_runs_out_together_is_the_callers_cancellation_and_not_a_timeout()
    {
        using var request = new CancellationTokenSource();
        using var bound = new PoolDeleteLimit(clock).Start(request.Token);

        request.Cancel();
        clock.Advance(PoolDeleteLimit.Span);

        bound.Token.IsCancellationRequested.Should().BeTrue();
        bound.Expired.Should().BeFalse();
    }
}
