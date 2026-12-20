using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Cluster;
using Reeve.Infrastructure.Plugins.Pools;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PoolDeleteLimitTests
{
    private readonly FakeTimeProvider clock = new();

    private PoolDeleteLimit Limit(TimeSpan? budget = null) =>
        new(Options.Create(new ClusterOptions { ActionTimeBudget = budget }), clock);

    [Fact]
    public void The_limit_is_the_action_budget_less_the_margin_and_the_default_budget_when_none_is_set()
    {
        Limit(TimeSpan.FromSeconds(20)).Span.Should().Be(TimeSpan.FromSeconds(18));
        Limit().Span.Should().Be(TimeSpan.FromSeconds(53));
    }

    [Fact]
    public void A_limit_that_runs_out_while_the_caller_waits_is_expired_and_cancels_the_token()
    {
        using var bound = Limit(TimeSpan.FromSeconds(20)).Start(CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(18));

        bound.Token.IsCancellationRequested.Should().BeTrue();
        bound.Expired.Should().BeTrue();
    }

    [Fact]
    public void A_caller_that_cancels_and_a_limit_that_runs_out_together_is_the_callers_cancellation_and_not_a_timeout()
    {
        using var request = new CancellationTokenSource();
        using var bound = Limit(TimeSpan.FromSeconds(20)).Start(request.Token);

        request.Cancel();
        clock.Advance(TimeSpan.FromSeconds(18));

        bound.Token.IsCancellationRequested.Should().BeTrue();
        bound.Expired.Should().BeFalse();
    }
}
