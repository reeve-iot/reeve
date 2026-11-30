using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.PluginRoll;

public sealed class PluginRollFenceCheckTests : IDisposable
{
    private const string Type = "com.example.sink";
    private static readonly Guid Intent = Guid.NewGuid();
    private static readonly Guid Turn = Guid.NewGuid();

    private readonly CancellationTokenSource _stopping = new();
    private readonly IPluginRollTurns _turns = Substitute.For<IPluginRollTurns>();
    private readonly FakeTimeProvider _clock = new();
    private readonly PluginRollFenceCheck _check;

    public PluginRollFenceCheckTests()
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.Renewed);
        _check = new PluginRollFenceCheck(
            lifetime, _turns, Options.Create(new PluginRollOptions { TurnLeaseSeconds = 30 }),
            new PluginRollMonotonicClock(_clock));
    }

    public void Dispose() => _stopping.Dispose();

    [Fact]
    public async Task Outside_a_turn_nothing_is_checked()
    {
        _stopping.Cancel();

        await _check.Invoking(c => c.CheckBeforeFenceAsync(default)).Should().NotThrowAsync();

        _check.StoppingInsideTurn.Should().BeFalse();
        await _turns.DidNotReceiveWithAnyArgs().RenewAsync(default!, default, default, default);
    }

    [Fact]
    public async Task A_finished_handle_reads_as_no_turn()
    {
        _stopping.Cancel();
        using (PluginRollAmbientTurn.Begin(Type, Intent, Turn))
        {
        }

        await _check.Invoking(c => c.CheckBeforeFenceAsync(default)).Should().NotThrowAsync();

        _check.StoppingInsideTurn.Should().BeFalse();
        await _turns.DidNotReceiveWithAnyArgs().RenewAsync(default!, default, default, default);
    }

    [Fact]
    public async Task A_live_turn_renews_its_own_row_and_is_licensed()
    {
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        await _check.Invoking(c => c.CheckBeforeFenceAsync(default)).Should().NotThrowAsync();

        await _turns.Received(1).RenewAsync(Type, Intent, Turn, Arg.Any<CancellationToken>());
        _check.StoppingInsideTurn.Should().BeFalse();
    }

    [Fact]
    public async Task Stopping_is_tested_before_the_database()
    {
        _turns.RenewAsync(default!, default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException("gone"));
        _stopping.Cancel();
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        (await Refusal()).Kind.Should().Be(RefusalKind.Stopping);

        _check.StoppingInsideTurn.Should().BeTrue();
        await _turns.DidNotReceiveWithAnyArgs().RenewAsync(default!, default, default, default);
    }

    [Fact]
    public async Task A_lost_lease_refuses_with_lease_lost()
    {
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.LeaseLost);
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        (await Refusal()).Kind.Should().Be(RefusalKind.LeaseLost);
    }

    [Fact]
    public async Task A_spent_budget_refuses_with_budget_spent()
    {
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(RenewResult.BudgetSpent);
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        (await Refusal()).Kind.Should().Be(RefusalKind.BudgetSpent);
    }

    [Fact]
    public async Task A_renewal_that_throws_refuses_with_lease_lost()
    {
        _turns.RenewAsync(default!, default, default, default).ThrowsAsyncForAnyArgs(new TimeoutException("partition"));
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        (await Refusal()).Kind.Should().Be(RefusalKind.LeaseLost);
    }

    [Theory]
    [InlineData(20_000)]
    [InlineData(45_000)]
    public async Task A_renewal_older_than_the_lease_minus_one_renewal_interval_by_the_holders_clock_refuses(int answeredAfterMs)
    {
        AnswerAfter(TimeSpan.FromMilliseconds(answeredAfterMs));
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        (await Refusal()).Kind.Should().Be(RefusalKind.LeaseLost);
    }

    [Fact]
    public async Task A_renewal_answered_inside_the_margin_is_licensed()
    {
        AnswerAfter(TimeSpan.FromMilliseconds(19_999));
        using var turn = PluginRollAmbientTurn.Begin(Type, Intent, Turn);

        await _check.Invoking(c => c.CheckBeforeFenceAsync(default)).Should().NotThrowAsync();
    }

    private void AnswerAfter(TimeSpan delay) =>
        _turns.RenewAsync(default!, default, default, default).ReturnsForAnyArgs(_ =>
        {
            _clock.Advance(delay);
            return RenewResult.Renewed;
        });

    private async Task<PluginRollTurnRefusedException> Refusal() =>
        (await _check.Invoking(c => c.CheckBeforeFenceAsync(default))
            .Should().ThrowAsync<PluginRollTurnRefusedException>()).Which;
}
