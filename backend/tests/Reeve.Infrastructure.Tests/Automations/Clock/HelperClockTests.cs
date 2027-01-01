using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations.Clock;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Tests.Helpers;
using Reeve.Infrastructure.Workflows.Waking;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Clock;

public sealed class HelperClockTests
{
    private readonly HelperGraphTestState _helpers = new();
    private readonly RecordingHelperRequests _requests = new();
    private readonly IHelperWaitingRuns _waitingRuns = Substitute.For<IHelperWaitingRuns>();

    [Fact]
    public async Task Every_helper_that_reads_the_time_is_evaluated()
    {
        var hourly = Helper("now:hour");
        var daily = Helper("now:dayofweek", "helper:vacation_mode");

        (await Clock().RequestClockDependentsAsync(CancellationToken.None)).Should().BeTrue();

        _requests.Requested.Should().BeEquivalentTo([hourly, daily]);
    }

    [Theory]
    [InlineData("device:kitchen:temperature")]
    [InlineData("helper:party_counter")]
    [InlineData("nowcast")]
    [InlineData("nowhere:value")]
    [InlineData("device:now:temperature")]
    public async Task A_helper_that_does_not_read_the_time_is_left_alone(string key)
    {
        Helper(key);

        await Clock().RequestClockDependentsAsync(CancellationToken.None);

        _requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_helper_with_a_dependency_is_evaluated_when_all_are_asked_for()
    {
        var onDevice = Helper("device:kitchen:temperature");
        var onTime = Helper("now:minute");

        (await Clock().RefreshAllAsync(CancellationToken.None)).Should().BeTrue();

        _requests.Requested.Should().BeEquivalentTo([onDevice, onTime]);
    }

    [Fact]
    public async Task The_runs_waiting_on_any_helper_are_asked_after_the_evaluations_were_asked_for()
    {
        var onDevice = Helper("device:kitchen:temperature");
        var alone = Helper();

        await Clock().RefreshAllAsync(CancellationToken.None);

        await _waitingRuns.Received(1).AskAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && ids.Contains(onDevice) && ids.Contains(alone)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Helpers_that_are_not_loaded_are_reported_as_not_asked_for()
    {
        (await Clock().RequestClockDependentsAsync(CancellationToken.None)).Should().BeFalse();
        (await Clock().RefreshAllAsync(CancellationToken.None)).Should().BeFalse();

        _requests.Requested.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_that_reaches_nobody_is_reported()
    {
        Helper("now:minute");
        _requests.AreReached = false;

        (await Clock().RefreshAllAsync(CancellationToken.None)).Should().BeFalse();
        await _waitingRuns.DidNotReceiveWithAnyArgs().AskAsync(default!, default);
    }

    private Guid Helper(params string[] keys)
    {
        var id = Guid.NewGuid();
        _helpers.SetDependencies(id, keys);
        return id;
    }

    private HelperClock Clock() =>
        new(_helpers.Graphs, _requests, Options.Create(new HelpersOptions()), _helpers.Helpers, _waitingRuns);
}
